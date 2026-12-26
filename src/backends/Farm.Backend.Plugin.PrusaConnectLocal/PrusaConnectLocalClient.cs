using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Backend client for a single device on a Prusa Connect Local server.
/// </summary>
/// <remarks>
/// <para>
/// The printer's backend URL identifies the device (<c>/api/v1/devices/{uuid}</c>); see
/// <see cref="PrusaConnectLocalDeviceUrl"/>. Reads are HTTP GETs issued through
/// <see cref="PrusaConnectLocalApi"/>. The writes are the pause, resume and stop lifecycle
/// commands, the printer controls of <see cref="PrusaConnectLocalControlVerb"/> and the dispatch pair of <see cref="UploadAndStartPrintAsync"/> (a G-code upload to
/// printer storage followed by one <c>core.command.start_print</c>); each is submitted once and
/// never replayed. PrintFarmer stays the queue owner: the server's own queue and slicer are never
/// used. The API key, when configured, is sent as a bearer token.
/// </para>
/// <para>
/// History from Prusa Connect Local is observational only. It never supplies
/// <see cref="HistoryListResponse.AuthorityEvidence"/>, so queue fences, completion
/// reconciliation and orphan recovery never treat it as an authoritative source.
/// </para>
/// </remarks>
public sealed partial class PrusaConnectLocalClient : IPrusaConnectLocalClient, ISupportsTemperatureHistory
{
    /// <summary>Maximum thumbnail size accepted.</summary>
    internal const int MaxThumbnailBytes = 10 * 1024 * 1024;

    internal const int DevicePageSize = 100;
    internal const int MaxDevicePages = 10;
    internal const int HistoryPageSize = 100;
    internal const int MaxHistoryPages = 20;
    internal const int MaxFileDirectoryDepth = 4;
    internal const int MaxFileRequests = 50;
    internal const int MaxFileItems = 2000;

    private static readonly string[] PrintableExtensions = [".gcode", ".bgcode", ".gco", ".g"];

    private static readonly HashSet<string> AllowedThumbnailTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "image/png",
        "image/jpeg",
        "image/webp",
    };

    private readonly HttpClient _httpClient;
    private readonly PrusaConnectLocalApi _api;
    private readonly ILogger<PrusaConnectLocalClient> _logger;
    private readonly BackendTimeoutSettings _timeouts;
    private readonly bool _ownsHttpClient;
    private int _disposed;

    /// <summary>Creates a client over a vetted HTTP client.</summary>
    /// <param name="httpClient">The vetted egress HTTP client.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="ownsHttpClient">Whether this client disposes <paramref name="httpClient"/>.</param>
    /// <param name="timeouts">Per-operation deadlines for dispatch; defaults when omitted.</param>
    public PrusaConnectLocalClient(
        HttpClient httpClient,
        ILogger<PrusaConnectLocalClient> logger,
        bool ownsHttpClient = false,
        BackendTimeoutSettings? timeouts = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClient = httpClient;
        _api = new PrusaConnectLocalApi(httpClient);
        _logger = logger;
        _timeouts = timeouts ?? new BackendTimeoutSettings();
        _ownsHttpClient = ownsHttpClient;
    }

    /// <inheritdoc />
    public PrinterControlCapabilities ControlCapabilities { get; } = new();

    internal PrusaConnectLocalTemperatureHistory? TemperatureHistory { get; init; }

    /// <inheritdoc />
    public Task<PrinterTemperatureHistoryDto> GetTemperatureHistoryAsync(
        Printer printer, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (TemperatureHistory is not { } history || !printer.IsEnabled)
        {
            return Task.FromResult(PrinterTemperatureHistoryDto.Empty);
        }

        (Uri origin, Guid device) = ParseOrThrow(printer.BackendUrl);
        return Task.FromResult(history.Read(printer.Id, origin, device, Bearer(printer.Credential), DateTime.UtcNow));
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalDeviceList> ListDevicesAsync(
        Uri serverUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(serverUrl);
        if (!serverUrl.IsAbsoluteUri ||
            (serverUrl.Scheme != Uri.UriSchemeHttp && serverUrl.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(serverUrl.UserInfo))
        {
            throw new ArgumentException("An absolute http(s) server URL without credentials is required.", nameof(serverUrl));
        }

        Uri origin = new UriBuilder(serverUrl.Scheme, serverUrl.Host, serverUrl.Port).Uri;
        List<PrusaConnectLocalDeviceSummary> devices = [];
        HashSet<Guid> seen = [];
        bool duplicateSeen = false;
        bool unreadablePrinterSeen = false;
        int? expectedTotal = null;
        int offset = 0;

        // Absent devices are only proven gone when the server reported a stable total and every
        // page up to it was read (issue #4264); anything else leaves coverage unknown.
        PrusaConnectLocalListingCompleteness completeness = PrusaConnectLocalListingCompleteness.PageLimitReached;
        for (int page = 0; page < MaxDevicePages; page++)
        {
            PclDeviceList list = await _api.GetJsonAsync<PclDeviceList>(
                PrusaConnectLocalApi.DeviceListUri(origin, DevicePageSize, offset), Bearer(credential), ct).ConfigureAwait(false);
            List<PclDevice> items = list.Items ?? [];
            foreach (PclDevice device in items)
            {
                if (!string.Equals(device.Kind ?? "printer", "printer", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!Guid.TryParseExact(device.Id, "D", out Guid id) || id == Guid.Empty)
                {
                    // A printer whose identity cannot be read may be a known device, so coverage is unproven.
                    unreadablePrinterSeen = true;
                    continue;
                }

                if (!seen.Add(id))
                {
                    duplicateSeen = true;
                    continue;
                }

                devices.Add(new PrusaConnectLocalDeviceSummary(
                    id,
                    PrusaConnectLocalDeviceUrl.Build(origin, id),
                    device.Name,
                    device.Model,
                    device.Serial,
                    device.Firmware,
                    device.Connected == true));
            }

            offset += items.Count;
            if (list.Total is not int total)
            {
                completeness = PrusaConnectLocalListingCompleteness.TotalNotReported;
                break;
            }

            if (total < 0 || offset > total || (expectedTotal is int previous && previous != total))
            {
                completeness = PrusaConnectLocalListingCompleteness.Inconsistent;
                break;
            }

            expectedTotal = total;
            if (offset >= total)
            {
                completeness = duplicateSeen || unreadablePrinterSeen
                    ? PrusaConnectLocalListingCompleteness.Inconsistent
                    : PrusaConnectLocalListingCompleteness.Complete;
                break;
            }

            if (items.Count == 0)
            {
                completeness = PrusaConnectLocalListingCompleteness.EndedBeforeTotal;
                break;
            }
        }

        return new PrusaConnectLocalDeviceList(devices, completeness);
    }

    /// <inheritdoc />
    public async Task<PrinterStatus> GetStatusAsync(string baseUrl, CancellationToken ct = default)
    {
        PrinterCompositeStatus status = await GetCompositeStatusAsync(baseUrl, ct).ConfigureAwait(false);
        return new PrinterStatus(status.IsOnline, status.State);
    }

    /// <inheritdoc />
    public Task<PrinterCompositeStatus> GetCompositeStatusAsync(string baseUrl, CancellationToken ct = default) =>
        GetCompositeStatusAsync(baseUrl, credential: null, ct);

    /// <summary>
    /// Reads the composite status with an optional credential.
    /// </summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="credential">Optional credential.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The composite status; offline when the server or device is unavailable.</returns>
    public async Task<PrinterCompositeStatus> GetCompositeStatusAsync(
        string baseUrl,
        PrinterCredential? credential,
        CancellationToken ct)
    {
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            return PrusaConnectLocalStateMapper.Offline();
        }

        try
        {
            string? bearer = Bearer(credential);
            DateTime observedAtUtc = DateTime.UtcNow;
            PclDevice device = await _api.GetJsonAsync<PclDevice>(
                PrusaConnectLocalApi.DeviceUri(origin, deviceId), bearer, ct).ConfigureAwait(false);
            if (device.Connected != true)
            {
                return PrusaConnectLocalStateMapper.Offline();
            }

            PclJob? current = null;
            try
            {
                PclDeviceJobs jobs = await _api.GetJsonAsync<PclDeviceJobs>(
                    PrusaConnectLocalApi.JobsUri(origin, deviceId), bearer, ct).ConfigureAwait(false);
                current = jobs.Current;
            }
            catch (PrusaConnectLocalApiException ex) when (ex.Kind != PrusaConnectLocalFailureKind.Auth)
            {
                _logger.LogDebug("Prusa Connect Local job read failed ({Kind})", ex.Kind);
            }

            PrusaConnectLocalChamberTargetRange? chamberRange =
                device.CapabilityEpoch is { } epoch && PrusaConnectLocalSensors.CanSetChamberTarget(device.Capabilities, device.Verbs)
                    ? await ReadChamberTargetRangeAsync(origin, deviceId, bearer, epoch, ct).ConfigureAwait(false)
                    : null;
            return PrusaConnectLocalStateMapper.MapComposite(
                device.Connected,
                device.State,
                current,
                CurrentJobThumbnailUrl(origin, deviceId, current)) with
            {
                Sensors = PrusaConnectLocalSensors.Build(device.State, device.Capabilities, device.Verbs, chamberRange, observedAtUtc),
            };
        }
        catch (PrusaConnectLocalApiException ex)
        {
            _logger.LogDebug("Prusa Connect Local status read failed ({Kind}, {Status})", ex.Kind, (int?)ex.StatusCode);
            return PrusaConnectLocalStateMapper.Offline();
        }
    }

    /// <inheritdoc />
    public async Task<StandardPrinterInfo> GetPrinterInformationAsync(
        string baseUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        PclDevice device = await _api.GetJsonAsync<PclDevice>(
            PrusaConnectLocalApi.DeviceUri(origin, deviceId), Bearer(credential), ct).ConfigureAwait(false);
        int? toolCount = device.State is null ? null : PrusaConnectLocalStateMapper.GetInt(device.State, "/tool_count");
        return new StandardPrinterInfo
        {
            Name = device.Name ?? string.Empty,
            Firmware = device.Firmware ?? string.Empty,
            Model = device.Model ?? string.Empty,
            BackendVersion = null,
            ApiVersion = "v1",
            ToolCount = toolCount,
            Serial = string.IsNullOrWhiteSpace(device.Serial) ? null : device.Serial,
        };
    }

    /// <inheritdoc />
    public async Task<PrinterJob?> GetJobAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        PclDeviceJobs jobs = await _api.GetJsonAsync<PclDeviceJobs>(
            PrusaConnectLocalApi.JobsUri(origin, deviceId), Bearer(credential), ct).ConfigureAwait(false);
        return MapCurrentJob(origin, deviceId, jobs.Current);
    }

    /// <inheritdoc />
    public Task<PrinterJob?> GetCurrentJobAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        GetJobAsync(baseUrl, credential, ct);

    /// <inheritdoc />
    public async Task<HistoryThumbnailContent?> GetCurrentJobThumbnailAsync(
        string baseUrl,
        string thumbnailUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        if (!IsValidThumbnailUri(origin, deviceId, thumbnailUrl, out Uri? uri))
        {
            _logger.LogWarning("Rejected Prusa Connect Local thumbnail URL outside the device thumbnail endpoint");
            return null;
        }

        return await FetchThumbnailAsync(uri, Bearer(credential), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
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
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        string? bearer = Bearer(credential);
        List<HistoryJob> jobs = [];
        HashSet<string> seen = new(StringComparer.Ordinal);
        string? cursor = null;
        int examined = 0;
        for (int page = 0; page < MaxHistoryPages; page++)
        {
            PclJobHistoryPage history = await _api.GetJsonAsync<PclJobHistoryPage>(
                PrusaConnectLocalApi.JobHistoryUri(origin, deviceId, HistoryPageSize, cursor), bearer, ct).ConfigureAwait(false);
            List<PclJob> items = history.Items ?? [];
            examined += items.Count;
            foreach (PclJob item in items)
            {
                HistoryJob? mapped = MapHistoryJob(origin, deviceId, item);
                if (mapped is not null && seen.Add(mapped.JobId))
                {
                    jobs.Add(mapped);
                }
            }

            // An empty (or repeated) cursor marks the end of history.
            if (string.IsNullOrEmpty(history.Cursor) || history.Cursor == cursor || items.Count == 0)
            {
                break;
            }

            cursor = history.Cursor;
        }

        double? sinceSeconds = since is DateTime s ? ToUnixSeconds(s) : null;
        double? beforeSeconds = before is DateTime b ? ToUnixSeconds(b) : null;
        IEnumerable<HistoryJob> filtered = jobs.Where(j =>
            (sinceSeconds is null || j.StartTime > sinceSeconds) &&
            (beforeSeconds is null || j.StartTime < beforeSeconds));
        filtered = string.Equals(order, "asc", StringComparison.OrdinalIgnoreCase)
            ? filtered.OrderBy(j => j.StartTime)
            : filtered.OrderByDescending(j => j.StartTime);

        List<HistoryJob> all = filtered.ToList();
        HistoryJob[] window = all
            .Skip(Math.Max(0, start ?? 0))
            .Take(limit is int l && l > 0 ? l : int.MaxValue)
            .ToArray();

        // AuthorityEvidence is intentionally left null: this history is non-authoritative.
        return new HistoryListResponse
        {
            Count = all.Count,
            Jobs = window,
            ExaminedSourceEntries = examined,
        };
    }

    /// <inheritdoc />
    public async Task<HistoryJob?> GetHistoryJobAsync(
        string baseUrl,
        string jobId,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        PclJob? job = await GetDeviceJobAsync(origin, deviceId, jobId, Bearer(credential), ct).ConfigureAwait(false);
        return job is null ? null : MapHistoryJob(origin, deviceId, job);
    }

    /// <inheritdoc />
    public Task<HistoryTotals?> GetHistoryTotalsAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        Task.FromResult<HistoryTotals?>(null);

    /// <inheritdoc />
    /// <remarks>Read-only backend: never sends a request and always reports failure.</remarks>
    public Task<bool> DeleteHistoryJobAsync(string baseUrl, string jobId, PrinterCredential? credential = null, CancellationToken ct = default) =>
        Task.FromResult(false);

    /// <inheritdoc />
    public async Task<HistoryThumbnailContent> GetHistoryThumbnailAsync(
        string baseUrl,
        string jobId,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        string? bearer = Bearer(credential);
        PclJob? job = await GetDeviceJobAsync(origin, deviceId, jobId, bearer, ct).ConfigureAwait(false);
        if (job is null || string.IsNullOrWhiteSpace(job.Path))
        {
            throw new KeyNotFoundException("History job thumbnail was not found.");
        }

        Uri uri = PrusaConnectLocalApi.ThumbnailUri(origin, deviceId, job.Path);
        return await FetchThumbnailAsync(uri, bearer, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException("History job thumbnail was not found.");
    }

    /// <inheritdoc />
    public async Task<List<PrinterFileInfo>> GetFileListAsync(
        string baseUrl,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        (Uri origin, Guid deviceId) = ParseOrThrow(baseUrl);
        string? bearer = Bearer(credential);
        PclStorageList storages = await _api.GetJsonAsync<PclStorageList>(
            PrusaConnectLocalApi.StoragesUri(origin, deviceId), bearer, ct).ConfigureAwait(false);

        List<PrinterFileInfo> files = [];
        Queue<(string Path, int Depth)> pending = new();
        foreach (PclStorage storage in storages.Items ?? [])
        {
            if (!string.IsNullOrWhiteSpace(storage.Mountpoint))
            {
                pending.Enqueue(("/" + storage.Mountpoint.Trim().Trim('/'), 0));
            }
        }

        int requests = 1;
        while (pending.Count > 0 && requests < MaxFileRequests && files.Count < MaxFileItems)
        {
            (string path, int depth) = pending.Dequeue();
            requests++;
            PclFileList listing;
            try
            {
                listing = await _api.GetJsonAsync<PclFileList>(
                    PrusaConnectLocalApi.FilesUri(origin, deviceId, path), bearer, ct).ConfigureAwait(false);
            }
            catch (PrusaConnectLocalApiException ex) when (ex.Kind == PrusaConnectLocalFailureKind.NotFound)
            {
                continue;
            }

            if (listing.Stale == true)
            {
                _logger.LogDebug("Prusa Connect Local reported a stale file listing; using it without refreshing");
            }

            foreach (PclFileEntry entry in listing.Items ?? [])
            {
                if (string.IsNullOrWhiteSpace(entry.Path))
                {
                    continue;
                }

                if (entry.Folder == true)
                {
                    if (depth + 1 < MaxFileDirectoryDepth)
                    {
                        pending.Enqueue(("/" + entry.Path.Trim('/'), depth + 1));
                    }

                    continue;
                }

                if (!IsPrintableFile(entry.Path))
                {
                    continue;
                }

                files.Add(new PrinterFileInfo
                {
                    Name = !string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.DisplayName : entry.Name ?? entry.Path,
                    Path = entry.Path,
                    Size = entry.Size,
                    Modified = entry.Modified?.ToUnixTimeSeconds(),
                    ThumbnailUrl = null,
                    ThumbnailPath = null,
                });
                if (files.Count >= MaxFileItems)
                {
                    break;
                }
            }
        }

        return files;
    }

    /// <inheritdoc />
    public Task<bool> TestConnectionAsync(string baseUrl, CancellationToken ct = default) =>
        TestConnectionAsync(baseUrl, credential: null, ct);

    /// <inheritdoc />
    public Task<bool> TestConnectionAsync(Uri baseUrl, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(baseUrl);
        return TestConnectionAsync(baseUrl.ToString(), credential: null, ct);
    }

    /// <summary>Tests that the device URL resolves to a device on the server.</summary>
    /// <param name="baseUrl">The device URL.</param>
    /// <param name="credential">Optional credential.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>true</c> when the device was read successfully.</returns>
    internal async Task<bool> TestConnectionAsync(string baseUrl, PrinterCredential? credential, CancellationToken ct)
    {
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            return false;
        }

        try
        {
            PclDevice device = await _api.GetJsonAsync<PclDevice>(
                PrusaConnectLocalApi.DeviceUri(origin, deviceId), Bearer(credential), ct).ConfigureAwait(false);
            return string.Equals(device.Id, deviceId.ToString("D"), StringComparison.OrdinalIgnoreCase);
        }
        catch (PrusaConnectLocalApiException ex)
        {
            _logger.LogDebug("Prusa Connect Local connection test failed ({Kind})", ex.Kind);
            return false;
        }
    }

    /// <inheritdoc />
    public async Task<bool> PauseAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        (await PauseWithOutcomeAsync(baseUrl, credential, ct).ConfigureAwait(false)).Status == BackendControlStatus.Accepted;

    /// <inheritdoc />
    public async Task<bool> ResumeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        (await ResumeWithOutcomeAsync(baseUrl, credential, ct).ConfigureAwait(false)).Status == BackendControlStatus.Accepted;

    /// <inheritdoc />
    public async Task<bool> CancelAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        (await CancelWithOutcomeAsync(baseUrl, credential, ct).ConfigureAwait(false)).Status == BackendControlStatus.Accepted;

    /// <inheritdoc />
    public async Task<BackendControlOutcome> PauseWithOutcomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        (await SendLifecycleCommandAsync(baseUrl, PrusaConnectLocalLifecycleVerb.PausePrint, credential, ct).ConfigureAwait(false)).Outcome;

    /// <inheritdoc />
    public async Task<BackendControlOutcome> ResumeWithOutcomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        (await SendLifecycleCommandAsync(baseUrl, PrusaConnectLocalLifecycleVerb.ResumePrint, credential, ct).ConfigureAwait(false)).Outcome;

    /// <inheritdoc />
    public async Task<BackendControlOutcome> CancelWithOutcomeAsync(string baseUrl, PrinterCredential? credential = null, CancellationToken ct = default) =>
        (await SendLifecycleCommandAsync(baseUrl, PrusaConnectLocalLifecycleVerb.StopPrint, credential, ct).ConfigureAwait(false)).Outcome;

    /// <inheritdoc />
    public async Task<PrusaConnectLocalCommandSubmission> SendLifecycleCommandAsync(
        string baseUrl,
        PrusaConnectLocalLifecycleVerb verb,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            BackendControlOutcome invalid = BackendControlOutcome.Rejected(
                "invalid_device_url",
                "The printer URL is not a Prusa Connect Local device URL; the command was not sent.");
            return new(invalid, null, false);
        }

        ct.ThrowIfCancellationRequested();
        PclCommandResponse response;
        try
        {
            // A fresh key per submission: the server only deduplicates while a command is running,
            // and an uncertain submission is never replayed by this client.
            response = await _api.SendLifecycleCommandAsync(
                PrusaConnectLocalApi.CommandsUri(origin, deviceId),
                verb,
                Guid.NewGuid().ToString("N"),
                Bearer(credential),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is PrusaConnectLocalApiException or HttpRequestException or IOException or OperationCanceledException)
        {
            _logger.LogWarning("Prusa Connect Local {Verb} delivery is unknown ({Failure})", verb, ex.GetType().Name);
            BackendControlOutcome lost = BackendControlOutcome.Unknown(
                "Prusa Connect Local did not answer; check the printer before retrying.");
            return new(lost, null, false);
        }

        return MapCommandResponse(response);
    }

    /// <inheritdoc />
    public async Task<PrusaConnectLocalCommandCompletion> GetCommandCompletionAsync(
        string baseUrl,
        string commandId,
        PrinterCredential? credential = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(commandId) ||
            !PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out _))
        {
            return PrusaConnectLocalCommandCompletion.Unknown;
        }

        PclHistoryCommand record;
        try
        {
            record = await _api.GetJsonAsync<PclHistoryCommand>(
                PrusaConnectLocalApi.CommandUri(origin, commandId), Bearer(credential), ct).ConfigureAwait(false);
        }
        catch (PrusaConnectLocalApiException ex)
        {
            _logger.LogDebug("Prusa Connect Local command record read failed ({Kind})", ex.Kind);
            return PrusaConnectLocalCommandCompletion.Unknown;
        }

        return MapCompletion(record);
    }

    /// <summary>
    /// Uploads G-code to printer storage and starts it with one <c>core.command.start_print</c>.
    /// </summary>
    /// <remarks>
    /// The upload cannot start a print, so every failure up to and including a transfer that did
    /// not verifiably finish (state <c>done</c>, every byte relayed, landed at the requested path)
    /// is <see cref="UploadAndPrintOutcome.FailedBeforeStart"/>. The start command is sent once
    /// with a fresh idempotency key. A refusal the server or printer proves is
    /// <see cref="UploadAndPrintOutcome.Rejected"/>; anything else after the start request may have
    /// left (timeouts, 5xx, 504, transport loss, an unreadable answer, a timed-out or
    /// outcome-unknown fault) is <see cref="UploadAndPrintOutcome.Unknown"/> and is never retried,
    /// so queue reconciliation decides from printer telemetry.
    /// </remarks>
    public async Task<UploadAndPrintResult> UploadAndStartPrintAsync(
        string baseUrl,
        string fileName,
        Stream fileContent,
        PrinterCredential? credential = null,
        IProgress<UploadAndPrintStage>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(fileContent);
        if (!PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId))
        {
            progress?.Report(UploadAndPrintStage.Failed);
            return UploadAndPrintResult.FailedBeforeStart(
                UploadAndPrintStage.Uploading,
                "The printer URL is not a Prusa Connect Local device URL; the print was not started.");
        }

        if (!IsValidUploadName(fileName))
        {
            progress?.Report(UploadAndPrintStage.Failed);
            return UploadAndPrintResult.FailedBeforeStart(
                UploadAndPrintStage.Uploading,
                "The file name is not valid for Prusa Connect Local; the print was not started.");
        }

        ct.ThrowIfCancellationRequested();
        string? bearer = Bearer(credential);
        progress?.Report(UploadAndPrintStage.Uploading);
        string landedPath;
        try
        {
            UploadFailure? failure;
            (failure, landedPath) = await UploadForStartAsync(origin, deviceId, fileName, fileContent, bearer, ct)
                .ConfigureAwait(false);
            if (failure is { } known)
            {
                progress?.Report(UploadAndPrintStage.Failed);
                return UploadAndPrintResult.FailedBeforeStart(known.Stage, known.Message, known.Reason);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is PrusaConnectLocalApiException or HttpRequestException or IOException
                                       or OperationCanceledException or JsonException or NotSupportedException)
        {
            // Nothing that could start a print has been sent yet. Any other exception type escapes,
            // and the caller reports it as Unknown so the claim is kept.
            bool timedOut = ex is PrusaConnectLocalApiException { InnerException: OperationCanceledException } or OperationCanceledException;
            PrusaConnectLocalApiException? apiFailure = ex as PrusaConnectLocalApiException;
            _logger.LogWarning(
                "Prusa Connect Local upload failed before the print was started ({Failure}, {PclFailureKind}, HTTP {PclStatus}, {PclCode}): {PclTitle} {PclDetail}",
                ex.GetType().Name,
                apiFailure?.Kind,
                (int?)apiFailure?.StatusCode,
                Bound(apiFailure?.ProblemCode),
                Bound(apiFailure?.ProblemTitle),
                Bound(apiFailure?.ProblemDetail));
            progress?.Report(UploadAndPrintStage.Failed);
            string detail = timedOut
                ? "Prusa Connect Local upload timed out; the print was not started."
                : "Prusa Connect Local upload did not complete; the print was not started.";
            UploadAndPrintFailureReason reason = apiFailure?.StatusCode switch
            {
                HttpStatusCode.Unauthorized => UploadAndPrintFailureReason.CredentialRejected,
                HttpStatusCode.Forbidden => UploadAndPrintFailureReason.NotPermitted,
                _ => UploadAndPrintFailureReason.Unspecified,
            };
            return UploadAndPrintResult.FailedBeforeStart(UploadAndPrintStage.Uploading, detail, reason);
        }

        progress?.Report(UploadAndPrintStage.StartingPrint);
        PclCommandResponse response;
        try
        {
            response = await _api.SendStartPrintCommandAsync(
                PrusaConnectLocalApi.CommandsUri(origin, deviceId),
                landedPath,
                Guid.NewGuid().ToString("N"),
                bearer,
                _timeouts.PrintControlTimeout,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is PrusaConnectLocalApiException or HttpRequestException or IOException or OperationCanceledException)
        {
            _logger.LogWarning("Prusa Connect Local print start delivery is unknown ({Failure})", ex.GetType().Name);
            progress?.Report(UploadAndPrintStage.Failed);
            return UploadAndPrintResult.Unknown(
                UploadAndPrintStage.StartingPrint,
                "Prusa Connect Local did not answer the print start; it may have started.");
        }

        UploadAndPrintResult result = MapStartResponse(response, landedPath);
        progress?.Report(result.Success ? UploadAndPrintStage.Completed : UploadAndPrintStage.Failed);
        if (!result.Success)
        {
            _logger.LogWarning(
                "Prusa Connect Local print start was not confirmed ({Outcome}, HTTP {PclStatus}, {PclCode}, {PclTitle}, {PclDetail}, fault {PclFaultCode}, {PclMachineReason})",
                result.Outcome,
                (int)response.StatusCode,
                Bound(response.Problem?.Code),
                Bound(response.Problem?.Title),
                Bound(response.Problem?.Detail),
                Bound(response.Result?.FaultCode),
                Bound(response.Result?.MachineReason));
        }

        return result;
    }

    /// <summary>
    /// Maps the start command answer. A 400/401/403/404/409/422 proves the server never sent it.
    /// A printer refusal (<c>200 ok:false</c>) is Rejected only for a stated fault code that proves the
    /// printer did not carry it out; the registry is open, so a missing or other code stays Unknown.
    /// </summary>
    internal static UploadAndPrintResult MapStartResponse(PclCommandResponse response, string landedPath)
    {
        PrusaConnectLocalCommandSubmission submission = MapCommandResponse(response);
        switch (submission.Outcome.Status)
        {
            case BackendControlStatus.Accepted:
                // The command id is not a print job id, so only the file identity is reported.
                return UploadAndPrintResult.Ok(backendFileIdentity: landedPath);
            case BackendControlStatus.Rejected:
                return UploadAndPrintResult.Fail(
                    UploadAndPrintStage.StartingPrint,
                    $"Prusa Connect Local refused the print start ({submission.Outcome.ErrorCode}): {submission.Outcome.ErrorDetail}");
            default:
                return UploadAndPrintResult.Unknown(
                    UploadAndPrintStage.StartingPrint,
                    submission.Outcome.ErrorDetail ?? "Prusa Connect Local print start outcome is unknown.");
        }
    }

    /// <summary>Checks an upload answer; returns null when the file verifiably landed at <paramref name="requestedPath"/>.</summary>
    internal static UploadFailure? CheckUpload(
        PclUploadResponse upload,
        string requestedPath,
        long length)
    {
        if (upload.StatusCode != HttpStatusCode.OK)
        {
            return DescribeUploadRefusal(upload.StatusCode, upload.Problem);
        }

        PclTransfer? transfer = upload.Result?.Transfer;
        if (transfer is null || string.IsNullOrWhiteSpace(upload.Result!.Path))
        {
            return (UploadAndPrintStage.Processing, "Prusa Connect Local returned an unreadable upload answer; the print was not started.");
        }

        if (!string.Equals(transfer.State?.Trim(), "done", StringComparison.OrdinalIgnoreCase))
        {
            string state = Bound(transfer.State) ?? "unknown";
            return (UploadAndPrintStage.Processing, $"Prusa Connect Local transfer ended {state}; the print was not started.");
        }

        if (transfer.BytesTotal != length || transfer.BytesSent != length)
        {
            return (UploadAndPrintStage.Processing, "Prusa Connect Local relayed a different number of bytes than were uploaded; the print was not started.");
        }

        if (!string.Equals(upload.Result.Path.Trim().TrimStart('/'), requestedPath, StringComparison.OrdinalIgnoreCase))
        {
            return (UploadAndPrintStage.Processing, "Prusa Connect Local stored the file under a different name; the print was not started.");
        }

        return null;
    }

    /// <summary>Whether a name is a single path segment Prusa Connect Local accepts unchanged.</summary>
    internal static bool IsValidUploadName(string? fileName) =>
        !string.IsNullOrEmpty(fileName) &&
        fileName.Length <= 255 &&
        fileName.Trim() == fileName &&
        !fileName.EndsWith('.') &&
        fileName is not ("." or "..") &&
        fileName.IndexOfAny(['/', '\\']) < 0 &&
        !fileName.Any(char.IsControl);

    private static bool IsProvenPrinterRefusal(string? code) =>
        code is "core.printer/COMMAND_REFUSED"
            or "core.printer/COMMAND_REFUSED_WITHOUT_REASON"
            or "core.printer/CAPABILITY_NOT_SUPPORTED";

    private async Task<(UploadFailure? Failure, string LandedPath)> UploadForStartAsync(
        Uri origin,
        Guid deviceId,
        string fileName,
        Stream fileContent,
        string? bearer,
        CancellationToken ct)
    {
        PclStorageList storages = await _api.GetJsonAsync<PclStorageList>(
            PrusaConnectLocalApi.StoragesUri(origin, deviceId), bearer, _timeouts.CommandTimeout, ct).ConfigureAwait(false);
        PclStorage? storage = ChooseUploadStorage(storages);
        if (storage is null)
        {
            return (new UploadFailure(UploadAndPrintStage.Uploading, "The printer reports no writable storage; the print was not started.", UploadAndPrintFailureReason.PrinterStorageUnavailable), string.Empty);
        }

        MemoryStream? buffered = null;
        try
        {
            Stream body = fileContent;
            if (!fileContent.CanSeek)
            {
                // Prusa Connect Local requires Content-Length before it reads the body.
                buffered = new MemoryStream();
                await fileContent.CopyToAsync(buffered, ct).ConfigureAwait(false);
                buffered.Position = 0;
                body = buffered;
            }

            long length = body.Length - body.Position;
            if (storage.FreeSpace is long free && free < length)
            {
                return (new UploadFailure(UploadAndPrintStage.Uploading, "The printer storage does not have room for the file; the print was not started.", UploadAndPrintFailureReason.PrinterStorageFull), string.Empty);
            }

            string requestedPath = storage.Name!.Trim().Trim('/') + "/" + fileName;
            PclDevice device = await _api.GetJsonAsync<PclDevice>(
                PrusaConnectLocalApi.DeviceUri(origin, deviceId), bearer, _timeouts.CommandTimeout, ct).ConfigureAwait(false);
            PclUploadResponse upload;
            if (TakesFileStraight(device))
            {
                upload = await _api.UploadFileContentAsync(
                    PrusaConnectLocalApi.FileContentUri(origin, deviceId, requestedPath),
                    body,
                    length,
                    bearer,
                    _timeouts.FileUploadTimeout,
                    ct).ConfigureAwait(false);
            }
            else
            {
                UploadFailure? stagingFailure;
                (stagingFailure, upload) = await SendThroughServerStorageAsync(
                    origin, deviceId, fileName, requestedPath, body, length, bearer, ct).ConfigureAwait(false);
                if (stagingFailure is not null)
                {
                    return (stagingFailure, string.Empty);
                }
            }

            if (!string.IsNullOrWhiteSpace(upload.Result?.Transfer?.Warning))
            {
                _logger.LogInformation("Prusa Connect Local could not confirm the stored file after transfer; relying on the transfer record");
            }

            if (upload.StatusCode != HttpStatusCode.OK)
            {
                LogRefusal("printer upload", upload.StatusCode, upload.Problem);
            }

            return (CheckUpload(upload, requestedPath, length), requestedPath);
        }
        finally
        {
            if (buffered is not null)
            {
                await buffered.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    internal const string FileUploadFeature = "core.feature.file_upload";
    internal const string FileUploadSequentialFeature = "core.feature.file_upload_sequential";

    /// <summary>
    /// Whether the printer takes an upload straight from the request body. Prusa Connect Local
    /// refuses that route with <c>core.printer/CAPABILITY_NOT_SUPPORTED</c> unless the printer
    /// declares both upload features; Buddy firmware never declares the sequential one.
    /// </summary>
    internal static bool TakesFileStraight(PclDevice device)
    {
        List<string> capabilities = device.Capabilities ?? [];
        return capabilities.Contains(FileUploadFeature, StringComparer.Ordinal) &&
               capabilities.Contains(FileUploadSequentialFeature, StringComparer.Ordinal);
    }

    /// <summary>
    /// Stages the file as a temporary copy in a server storage, then asks the server once to send it
    /// to the printer. The server deletes the temporary copy after the transfer.
    /// </summary>
    private async Task<(UploadFailure? Failure, PclUploadResponse Upload)> SendThroughServerStorageAsync(
        Uri origin,
        Guid deviceId,
        string fileName,
        string requestedPath,
        Stream body,
        long length,
        string? bearer,
        CancellationToken ct)
    {
        PclUploadResponse none = new(HttpStatusCode.OK, null, null);
        PclServerStorageList serverStorages = await _api.GetJsonAsync<PclServerStorageList>(
            PrusaConnectLocalApi.ServerStoragesUri(origin), bearer, _timeouts.CommandTimeout, ct).ConfigureAwait(false);
        PclServerStorage? staging = ChooseServerStorage(serverStorages, fileName);
        if (staging is null)
        {
            return (new UploadFailure(UploadAndPrintStage.Uploading, "Prusa Connect Local has no writable server storage to stage the file for this printer; add one in Prusa Connect Local. The print was not started.", UploadAndPrintFailureReason.NoStagingStorage), none);
        }

        string stagingName = staging.Name!.Trim();
        PclStorageUploadResponse staged = await _api.UploadToServerStorageAsync(
            PrusaConnectLocalApi.ServerStorageTemporaryContentUri(origin, stagingName, fileName),
            body,
            length,
            bearer,
            _timeouts.FileUploadTimeout,
            ct).ConfigureAwait(false);
        if (staged.StatusCode != HttpStatusCode.OK)
        {
            LogRefusal("server storage upload", staged.StatusCode, staged.Problem);
            return (DescribeUploadRefusal(staged.StatusCode, staged.Problem), none);
        }

        string? source = staged.Result?.Path?.Trim();
        if (string.IsNullOrEmpty(source) || staged.Result!.Bytes != length)
        {
            return ((UploadAndPrintStage.Processing, "Prusa Connect Local returned an unreadable staging answer; the print was not started."), none);
        }

        PclUploadResponse sent = await _api.SendDeviceFileAsync(
            PrusaConnectLocalApi.SendDeviceFileUri(origin, deviceId),
            new PclDeviceUpload { Path = requestedPath, Source = source, Storage = stagingName, Replace = true },
            bearer,
            _timeouts.FileUploadTimeout,
            ct).ConfigureAwait(false);
        return (null, sent);
    }

    /// <summary>The first server storage that accepts writes and the file's extension.</summary>
    internal static PclServerStorage? ChooseServerStorage(PclServerStorageList storages, string fileName)
    {
        string extension = Path.GetExtension(fileName);
        return (storages.Items ?? []).FirstOrDefault(s =>
            s.Write == true &&
            !string.IsNullOrWhiteSpace(s.Name) &&
            (s.AllowedExtensions is not { Count: > 0 } allowed ||
             allowed.Any(e => string.Equals("." + e.Trim().TrimStart('.'), extension, StringComparison.OrdinalIgnoreCase))));
    }

    /// <summary>Explains a refused upload or staging request; the print was never started.</summary>
    internal static UploadFailure DescribeUploadRefusal(HttpStatusCode status, PclProblem? problem)
    {
        string code = Bound(problem?.Code) ?? $"pcl_http_{(int)status}";
        return status switch
        {
            HttpStatusCode.Unauthorized => new(
                UploadAndPrintStage.Uploading,
                $"Prusa Connect Local did not accept the API token ({code}); update the token under Edit server. The print was not started.",
                UploadAndPrintFailureReason.CredentialRejected),
            HttpStatusCode.Forbidden => new(
                UploadAndPrintStage.Uploading,
                $"Prusa Connect Local refused the upload ({code}); the print was not started.",
                UploadAndPrintFailureReason.NotPermitted),
            _ when code == "core.printer/TRANSFER_REFUSED" => new(
                UploadAndPrintStage.Uploading,
                $"The printer refused the file ({code}); check that its storage has room. The print was not started.",
                UploadAndPrintFailureReason.PrinterStorageFull),
            _ when code == "core.printer/CAPABILITY_NOT_SUPPORTED" => new(
                UploadAndPrintStage.Uploading,
                $"The printer cannot be sent a file this way ({code}); the print was not started.",
                UploadAndPrintFailureReason.PrinterCannotReceiveFile),
            _ => new(UploadAndPrintStage.Uploading, $"Prusa Connect Local refused the upload ({code}); the print was not started."),
        };
    }

    private void LogRefusal(string step, HttpStatusCode status, PclProblem? problem) =>
        _logger.LogWarning(
            "Prusa Connect Local refused the {Step} with HTTP {PclStatus} ({PclCode}, {PclTitle}, {PclDetail}, problem status {PclProblemStatus})",
            step,
            (int)status,
            Bound(problem?.Code),
            Bound(problem?.Title),
            Bound(problem?.Detail),
            problem?.Status);

    /// <summary>A failure before any request that could start a print was sent.</summary>
    internal readonly record struct UploadFailure(
        UploadAndPrintStage Stage,
        string Message,
        UploadAndPrintFailureReason Reason = UploadAndPrintFailureReason.Unspecified)
    {
        public static implicit operator UploadFailure((UploadAndPrintStage Stage, string Message) failure) =>
            new(failure.Stage, failure.Message);
    }

    /// <summary>Prefers USB storage, then the first other storage the printer reports writable.</summary>
    internal static PclStorage? ChooseUploadStorage(PclStorageList storages)
    {
        List<PclStorage> writable = (storages.Items ?? [])
            .Where(s => s.ReadOnly == false && !string.IsNullOrWhiteSpace(s.Name?.Trim().Trim('/')))
            .ToList();
        return writable.FirstOrDefault(s => string.Equals(s.Name!.Trim().Trim('/'), "usb", StringComparison.OrdinalIgnoreCase))
            ?? writable.FirstOrDefault();
    }

    internal static PrusaConnectLocalCommandSubmission MapCommandResponse(PclCommandResponse response)
    {
        if (response.StatusCode == HttpStatusCode.OK)
        {
            PclPrinterResult? result = response.Result;
            if (result?.Ok == true)
            {
                return new(BackendControlOutcome.Accepted(), Bound(result.CommandId), result.Pending == true);
            }

            if (result?.Ok == false && result.Pending != true && result.Duplicate != true &&
                Bound(result.FaultCode) is { } faultCode &&
                IsProvenPrinterRefusal(faultCode))
            {
                BackendControlOutcome refused = BackendControlOutcome.Rejected(
                    faultCode,
                    Bound(result.MachineReason) ?? "The printer refused the command.");
                return new(refused, Bound(result.CommandId), false);
            }

            BackendControlOutcome unreadable = BackendControlOutcome.Unknown(
                "Prusa Connect Local could not confirm the command outcome; check the printer before retrying.");
            return new(unreadable, null, false);
        }

        // The server validates the command before it reaches the printer, so these statuses prove it was not sent.
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            PclProblem? problem = response.Problem;
            BackendControlOutcome notSent = BackendControlOutcome.Rejected(
                Bound(problem?.Code) ?? $"pcl_http_{(int)response.StatusCode}",
                Bound(problem?.Detail) ?? Bound(problem?.Title) ?? "Prusa Connect Local refused the command before sending it.");
            return new(notSent, null, false);
        }

        BackendControlOutcome unknown = BackendControlOutcome.Unknown(
            $"Prusa Connect Local returned HTTP {(int)response.StatusCode}; check the printer before retrying.");
        return new(unknown, null, false);
    }

    internal static PrusaConnectLocalCommandCompletion MapCompletion(PclHistoryCommand record)
    {
        if (record.OutcomeUnknown == true)
        {
            return PrusaConnectLocalCommandCompletion.Unknown;
        }

        return record.Status?.Trim().ToLowerInvariant() switch
        {
            null or "" => PrusaConnectLocalCommandCompletion.Open,
            "succeeded" => PrusaConnectLocalCommandCompletion.Succeeded,
            "failed" or "refused" or "unauthorized" => PrusaConnectLocalCommandCompletion.Failed,
            _ => PrusaConnectLocalCommandCompletion.Unknown,
        };
    }

    private static string? Bound(string? value)
    {
        const int MaxLength = 200;
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        string trimmed = string.Concat(value.Select(ch => char.IsControl(ch) ? ' ' : ch)).Trim();
        return trimmed.Length <= MaxLength ? trimmed : trimmed[..MaxLength];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_ownsHttpClient)
        {
#pragma warning disable IDISP007 // The client was created for this instance and ownership was transferred.
            _httpClient.Dispose();
#pragma warning restore IDISP007
        }
    }

    /// <summary>Maps a job into a history entry.</summary>
    /// <param name="origin">Server origin.</param>
    /// <param name="deviceId">Device id.</param>
    /// <param name="job">The job.</param>
    /// <returns>The history entry, or <c>null</c> when the job lacks an id or start time.</returns>
    internal static HistoryJob? MapHistoryJob(Uri origin, Guid deviceId, PclJob job)
    {
        if (string.IsNullOrWhiteSpace(job.Id) || job.Started is not DateTimeOffset started)
        {
            return null;
        }

        double startSeconds = started.ToUnixTimeMilliseconds() / 1000.0;
        double? endSeconds = job.Ended is DateTimeOffset ended ? ended.ToUnixTimeMilliseconds() / 1000.0 : null;
        double duration = endSeconds is double e && e >= startSeconds ? e - startSeconds : 0;

        Dictionary<string, object> metadata = [];
        string? deviceJobId = DeviceJobIdString(job.DeviceJobId);
        if (deviceJobId is not null)
        {
            metadata["device_job_id"] = deviceJobId;
        }

        if (!string.IsNullOrWhiteSpace(job.Path))
        {
            metadata["path"] = job.Path;
        }

        return new HistoryJob
        {
            JobId = job.Id,
            Exists = false,
            StartTime = startSeconds,
            EndTime = endSeconds,
            PrintDuration = duration,
            TotalDuration = duration,
            Filename = PrusaConnectLocalStateMapper.JobFileName(job) ?? PrusaConnectLocalStateMapper.JobName(job) ?? string.Empty,
            Status = MapHistoryStatus(job),
            Metadata = metadata,
            ThumbnailUrl = string.IsNullOrWhiteSpace(job.Path)
                ? null
                : PrusaConnectLocalApi.ThumbnailUri(origin, deviceId, job.Path).ToString(),
        };
    }

    /// <summary>Maps a job outcome/state to the shared history status vocabulary.</summary>
    /// <param name="job">The job.</param>
    /// <returns>The status string.</returns>
    internal static string MapHistoryStatus(PclJob job)
    {
        string outcome = (job.Outcome ?? string.Empty).Trim().ToLowerInvariant();
        string state = (job.State ?? string.Empty).Trim().ToLowerInvariant();
        string key = outcome.Length > 0 ? outcome : state;
        return key switch
        {
            "finished" or "completed" or "complete" => "completed",
            "stopped" or "cancelled" or "canceled" or "aborted" => "cancelled",
            "error" or "failed" => "error",
            _ when job.Ended is null && PrusaConnectLocalStateMapper.IsActiveJobState(state) => "in_progress",

            // Unknown vocabulary is never passed through: consumers must not mistake it for a known outcome.
            _ => "unknown",
        };
    }

    internal static PrinterJob? MapCurrentJob(Uri origin, Guid deviceId, PclJob? job)
    {
        if (job is null)
        {
            return null;
        }

        double? elapsed = job.Started is DateTimeOffset started
            ? Math.Max(0, ((job.Ended ?? DateTimeOffset.UtcNow) - started).TotalSeconds)
            : null;
        return new PrinterJob(
            PrintState: string.IsNullOrWhiteSpace(job.State) ? null : job.State.Trim().ToLowerInvariant(),
            Progress: job.Progress is double p && double.IsFinite(p) ? Math.Clamp(p, 0, 100) : null,
            JobName: PrusaConnectLocalStateMapper.JobName(job),
            ThumbnailUrl: CurrentJobThumbnailUrl(origin, deviceId, job),
            PrintDurationSeconds: elapsed);
    }

    internal static string? CurrentJobThumbnailUrl(Uri origin, Guid deviceId, PclJob? job) =>
        job is null || string.IsNullOrWhiteSpace(job.Path)
            ? null
            : PrusaConnectLocalApi.ThumbnailUri(origin, deviceId, job.Path).ToString();

    internal static bool IsValidThumbnailUri(Uri origin, Guid deviceId, string? thumbnailUrl, [NotNullWhen(true)] out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(thumbnailUrl) ||
            !Uri.TryCreate(thumbnailUrl, UriKind.Absolute, out Uri? parsed) ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Fragment) ||
            !string.Equals(parsed.Scheme, origin.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parsed.Host, origin.Host, StringComparison.OrdinalIgnoreCase) ||
            parsed.Port != origin.Port ||
            !string.Equals(parsed.AbsolutePath, PrusaConnectLocalApi.ThumbnailPath(deviceId), StringComparison.Ordinal) ||
            !parsed.Query.StartsWith("?path=", StringComparison.Ordinal) ||
            parsed.Query.Contains('&', StringComparison.Ordinal))
        {
            return false;
        }

        uri = parsed;
        return true;
    }

    internal static bool IsPrintableFile(string path) =>
        PrintableExtensions.Any(ext => path.EndsWith(ext, StringComparison.OrdinalIgnoreCase));

    internal static bool HasImageSignature(ReadOnlySpan<byte> content, string contentType) => contentType switch
    {
        "image/png" => content.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]),
        "image/jpeg" => content.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]),
        "image/webp" => content.Length >= 12 &&
            content[..4].SequenceEqual("RIFF"u8) &&
            content.Slice(8, 4).SequenceEqual("WEBP"u8),
        _ => false,
    };

    private Task<HistoryThumbnailContent?> FetchThumbnailAsync(Uri uri, string? bearer, CancellationToken ct) =>
        _api.WithRequestTimeoutAsync(token => FetchThumbnailCoreAsync(uri, bearer, token), ct);

    private async Task<HistoryThumbnailContent?> FetchThumbnailCoreAsync(Uri uri, string? bearer, CancellationToken ct)
    {
        using HttpResponseMessage response = await _api.SendGetAsync(
            uri, bearer, "image/png, image/jpeg, image/webp", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NoContent or HttpStatusCode.NotFound)
        {
            return null;
        }

        await PrusaConnectLocalApi.EnsureSuccessAsync(response, ct).ConfigureAwait(false);
        string? contentType = response.Content.Headers.ContentType?.MediaType?.Trim().ToLowerInvariant();
        if (contentType is null || !AllowedThumbnailTypes.Contains(contentType))
        {
            throw new InvalidDataException("Prusa Connect Local returned an unsupported thumbnail content type.");
        }

        byte[] content = await PrusaConnectLocalApi.ReadBoundedAsync(response.Content, MaxThumbnailBytes, ct).ConfigureAwait(false);
        if (!HasImageSignature(content, contentType))
        {
            throw new InvalidDataException("Prusa Connect Local thumbnail content does not match its content type.");
        }

        return new HistoryThumbnailContent(content, contentType);
    }

    private async Task<PclJob?> GetDeviceJobAsync(Uri origin, Guid deviceId, string jobId, string? bearer, CancellationToken ct)
    {
        if (!Guid.TryParseExact(jobId, "D", out Guid id) || id == Guid.Empty)
        {
            return null;
        }

        try
        {
            PclJob job = await _api.GetJsonAsync<PclJob>(PrusaConnectLocalApi.JobUri(origin, id), bearer, ct).ConfigureAwait(false);

            // Job ids are server-wide; refuse a job that belongs to a different device.
            return Guid.TryParse(job.DeviceId, out Guid owner) && owner == deviceId ? job : null;
        }
        catch (PrusaConnectLocalApiException ex) when (ex.Kind == PrusaConnectLocalFailureKind.NotFound)
        {
            return null;
        }
    }

    private static (Uri Origin, Guid DeviceId) ParseOrThrow(string baseUrl) =>
        PrusaConnectLocalDeviceUrl.TryParse(baseUrl, out Uri? origin, out Guid deviceId)
            ? (origin, deviceId)
            : throw new ArgumentException(
                "The Prusa Connect Local printer URL must be http(s)://host:port/api/v1/devices/{device-uuid}.",
                nameof(baseUrl));

    internal static string? Bearer(PrinterCredential? credential) =>
        string.IsNullOrWhiteSpace(credential?.ApiKey) ? null : credential.ApiKey.Trim();

    private static string? DeviceJobIdString(JsonElement? value) => value?.ValueKind switch
    {
        JsonValueKind.String => value.Value.GetString(),
        JsonValueKind.Number => value.Value.GetRawText(),
        _ => null,
    };

    private static double ToUnixSeconds(DateTime value)
    {
        DateTime utc = value.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(value, DateTimeKind.Utc)
            : value.ToUniversalTime();
        return new DateTimeOffset(utc).ToUnixTimeMilliseconds() / 1000.0;
    }
}
