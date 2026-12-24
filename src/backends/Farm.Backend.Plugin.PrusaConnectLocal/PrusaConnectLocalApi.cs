using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>Classifies a failed Prusa Connect Local request.</summary>
internal enum PrusaConnectLocalFailureKind
{
    /// <summary>The server rejected the credential (401/403).</summary>
    Auth,

    /// <summary>The device or resource does not exist (404).</summary>
    NotFound,

    /// <summary>The server is unreachable, timed out or returned a server error.</summary>
    Unreachable,

    /// <summary>The server returned an unexpected status or a malformed body.</summary>
    Protocol,
}

/// <summary>A typed Prusa Connect Local request failure.</summary>
/// <remarks>Derives from <see cref="HttpRequestException"/> so shared callers treat it as an upstream failure.</remarks>
internal sealed class PrusaConnectLocalApiException : HttpRequestException
{
    public PrusaConnectLocalApiException()
        : this(PrusaConnectLocalFailureKind.Protocol, null, "Prusa Connect Local request failed.")
    {
    }

    public PrusaConnectLocalApiException(string message)
        : this(PrusaConnectLocalFailureKind.Protocol, null, message)
    {
    }

    public PrusaConnectLocalApiException(string message, Exception innerException)
        : this(PrusaConnectLocalFailureKind.Protocol, null, message, innerException: innerException)
    {
    }

    public PrusaConnectLocalApiException(
        PrusaConnectLocalFailureKind kind,
        HttpStatusCode? statusCode,
        string message,
        string? problemTitle = null,
        string? problemDetail = null,
        Exception? innerException = null)
        : base(message, innerException, statusCode)
    {
        Kind = kind;
        ProblemTitle = problemTitle;
        ProblemDetail = problemDetail;
    }

    /// <summary>The failure classification.</summary>
    public PrusaConnectLocalFailureKind Kind { get; }

    /// <summary>The RFC 9457 problem title, when supplied.</summary>
    public string? ProblemTitle { get; }

    /// <summary>The RFC 9457 problem detail, when supplied.</summary>
    public string? ProblemDetail { get; }

    /// <summary>The Prusa Connect Local problem code, when supplied.</summary>
    public string? ProblemCode { get; init; }
}

/// <summary>The only command verbs this backend may send. There is deliberately no raw G-code verb.</summary>
public enum PrusaConnectLocalLifecycleVerb
{
    PausePrint,
    ResumePrint,
    StopPrint,
}

/// <summary>
/// The printer-control verbs this backend may send (PCL v0.1.0-beta.4 command registry). Each is
/// advertised only when the device record lists it. There is deliberately no raw G-code verb.
/// </summary>
public enum PrusaConnectLocalControlVerb
{
    Home,
    Move,
    MoveZ,
    MoveE,
    SetNozzleTemperature,
    SetBedTemperature,
    SetSpeed,
    SetFlow,
    SetChamberTargetTemperature,
}

/// <summary>The status and parsed body of a command submission.</summary>
/// <param name="StatusCode">The HTTP status returned by the server.</param>
/// <param name="Result">The printer result for HTTP 200; null when absent or malformed.</param>
/// <param name="Problem">The problem document for an error status, when supplied.</param>
internal sealed record PclCommandResponse(HttpStatusCode StatusCode, PclPrinterResult? Result, PclProblem? Problem);

/// <summary>The status and parsed body of a file upload.</summary>
/// <param name="StatusCode">The HTTP status returned by the server.</param>
/// <param name="Result">The upload answer for HTTP 200; null when absent or malformed.</param>
/// <param name="Problem">The problem document for an error status, when supplied.</param>
internal sealed record PclUploadResponse(HttpStatusCode StatusCode, PclSendFileResult? Result, PclProblem? Problem);

/// <summary>
/// Low-level transport for the Prusa Connect Local HTTP API.
/// </summary>
/// <remarks>
/// Reads are created by <see cref="SendGetAsync"/>, which only constructs
/// <see cref="HttpMethod.Get"/> messages. There are exactly six write paths, none of which
/// retries: <see cref="SendLifecycleCommandAsync"/> POSTs one of the
/// <see cref="PrusaConnectLocalLifecycleVerb"/> values, <see cref="SendControlCommandAsync"/> POSTs
/// one of the <see cref="PrusaConnectLocalControlVerb"/> values, <see cref="SendStartPrintCommandAsync"/>
/// POSTs <c>core.command.start_print</c> for one file path, <see cref="UploadFileContentAsync"/>
/// PUTs G-code bytes to printer storage, <see cref="UploadToServerStorageAsync"/> PUTs them as a
/// temporary copy into a server storage, and <see cref="SendDeviceFileAsync"/> asks the server to
/// send such a copy to printer storage. None of the last three can start a print. The bearer token is
/// attached only when supplied and is never logged. The transport borrows the injected (vetted
/// egress) client and owns no disposable state.
/// </remarks>
internal sealed class PrusaConnectLocalApi
{
    /// <summary>Maximum JSON response body accepted.</summary>
    public const int MaxJsonBytes = 4 * 1024 * 1024;

    /// <summary>Telemetry event type carried on the event stream.</summary>
    public const string TelemetryEventType = "com.prusa.connect.device.telemetry.sampled";

    private const int MaxProblemBytes = 16 * 1024;

    private static readonly TimeSpan ProblemReadBudget = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan FallbackRequestTimeout = TimeSpan.FromSeconds(30);

    private readonly HttpClient _httpClient;

    /// <summary>Creates the API wrapper.</summary>
    /// <param name="httpClient">The vetted egress client (borrowed, not owned).</param>
    /// <param name="requestTimeout">
    /// Deadline covering both the send and the bounded body read of non-streaming requests.
    /// Defaults to the client's timeout, or 30 seconds when the client has none.
    /// </param>
    public PrusaConnectLocalApi(HttpClient httpClient, TimeSpan? requestTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        RequestTimeout = requestTimeout
            ?? (httpClient.Timeout > TimeSpan.Zero && httpClient.Timeout != Timeout.InfiniteTimeSpan
                ? httpClient.Timeout
                : FallbackRequestTimeout);
    }

    /// <summary>Deadline applied to the send and body read of each non-streaming request.</summary>
    public TimeSpan RequestTimeout { get; }

    public static Uri DeviceUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/devices/{deviceId:D}");

    public static Uri DeviceListUri(Uri origin, int limit, int offset) =>
        new(origin, string.Create(CultureInfo.InvariantCulture, $"api/v1/devices?limit={limit}&offset={offset}"));

    public static Uri CapabilitiesUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/devices/{deviceId:D}/capabilities");

    public static Uri JobsUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/devices/{deviceId:D}/jobs");

    public static Uri JobHistoryUri(Uri origin, Guid deviceId, int limit, string? cursor)
    {
        string query = string.Create(CultureInfo.InvariantCulture, $"limit={limit}");
        if (!string.IsNullOrEmpty(cursor))
        {
            query += "&cursor=" + Uri.EscapeDataString(cursor);
        }

        return new Uri(origin, $"api/v1/devices/{deviceId:D}/jobs/history?{query}");
    }

    public static Uri JobUri(Uri origin, Guid jobId) =>
        new(origin, $"api/v1/jobs/{jobId:D}");

    public static Uri StoragesUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/devices/{deviceId:D}/storages");

    public static Uri FilesUri(Uri origin, Guid deviceId, string path) =>
        new(origin, $"api/v1/devices/{deviceId:D}/files?path={Uri.EscapeDataString(path)}");

    public static string ThumbnailPath(Guid deviceId) =>
        $"/api/v1/devices/{deviceId:D}/files/thumbnail";

    /// <summary>Builds the thumbnail URL for a file; the server expects no leading slash.</summary>
    public static Uri ThumbnailUri(Uri origin, Guid deviceId, string filePath) =>
        new(origin, $"{ThumbnailPath(deviceId)[1..]}?path={Uri.EscapeDataString(filePath.TrimStart('/'))}");

    public static Uri CamerasUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/cameras?device={deviceId:D}");

    /// <summary>Builds the snapshot URL; the caller must have validated the camera name.</summary>
    public static Uri CameraSnapshotUri(Uri origin, string cameraName) =>
        new(origin, $"api/v1/cameras/{Uri.EscapeDataString(cameraName)}/snapshot");

    public static Uri EventsUri(Uri origin) =>
        new(origin, $"api/v1/events?types={Uri.EscapeDataString(TelemetryEventType)}");

    public static Uri CommandsUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/devices/{deviceId:D}/commands");

    public static Uri CommandUri(Uri origin, string commandId) =>
        new(origin, $"api/v1/commands/{Uri.EscapeDataString(commandId)}");

    /// <summary>
    /// Upload target for a storage-prefixed relative path (for example <c>usb/part.bgcode</c>).
    /// <c>replace=true</c> matches the same-name overwrite every other backend uses, so the
    /// landed path stays the deterministic name the dispatch attempt persisted.
    /// </summary>
    public static Uri FileContentUri(Uri origin, Guid deviceId, string path) =>
        new(origin, $"api/v1/devices/{deviceId:D}/files/content?path={Uri.EscapeDataString(path)}&replace=true");

    /// <summary>The server's own storage resources.</summary>
    public static Uri ServerStoragesUri(Uri origin) =>
        new(origin, "api/v1/storages");

    /// <summary>
    /// Temporary-copy upload target in a server storage. The server picks the folder and uses
    /// only the file name, so a temporary copy never collides with another.
    /// </summary>
    public static Uri ServerStorageTemporaryContentUri(Uri origin, string storage, string fileName) =>
        new(origin, $"api/v1/storages/{Uri.EscapeDataString(storage)}/content?path={Uri.EscapeDataString(fileName)}&temporary=true");

    /// <summary>Sends a server-held file to a printer (<c>send-device-file</c>).</summary>
    public static Uri SendDeviceFileUri(Uri origin, Guid deviceId) =>
        new(origin, $"api/v1/devices/{deviceId:D}/files");

    /// <summary>The wire verb that starts a print of a file the printer holds.</summary>
    public const string StartPrintVerb = "core.command.start_print";

    /// <summary>The wire verb for a lifecycle command (PCL v0.1.0-beta.4 command registry).</summary>
    public static string VerbName(PrusaConnectLocalLifecycleVerb verb) => verb switch
    {
        PrusaConnectLocalLifecycleVerb.PausePrint => "core.command.pause_print",
        PrusaConnectLocalLifecycleVerb.ResumePrint => "core.command.resume_print",
        PrusaConnectLocalLifecycleVerb.StopPrint => "core.command.stop_print",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    /// <summary>
    /// Submits one lifecycle command exactly once. Timeouts and transport failures surface as
    /// <see cref="PrusaConnectLocalFailureKind.Unreachable"/>; HTTP statuses are returned to the
    /// caller for classification. Never retries.
    /// </summary>
    public Task<PclCommandResponse> SendLifecycleCommandAsync(
        Uri commandsUri,
        PrusaConnectLocalLifecycleVerb verb,
        string idempotencyKey,
        string? bearerToken,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commandsUri);
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        string body = JsonSerializer.Serialize(
            new PclPrinterCommand { Verb = VerbName(verb), Key = idempotencyKey }, PclJson.Options);
        return WithRequestTimeoutAsync(token => SendCommandCoreAsync(commandsUri, body, bearerToken, token), ct);
    }

    /// <summary>The wire verb for a printer-control command (PCL v0.1.0-beta.4 command registry).</summary>
    public static string ControlVerbName(PrusaConnectLocalControlVerb verb) => verb switch
    {
        PrusaConnectLocalControlVerb.Home => "core.command.home",
        PrusaConnectLocalControlVerb.Move => "core.command.move",
        PrusaConnectLocalControlVerb.MoveZ => "core.command.move_z",
        PrusaConnectLocalControlVerb.MoveE => "core.command.move_e",
        PrusaConnectLocalControlVerb.SetNozzleTemperature => "core.command.set_nozzle_temperature",
        PrusaConnectLocalControlVerb.SetBedTemperature => "core.command.set_bed_temperature",
        PrusaConnectLocalControlVerb.SetSpeed => "core.command.set_speed",
        PrusaConnectLocalControlVerb.SetFlow => "core.command.set_flow",
        PrusaConnectLocalControlVerb.SetChamberTargetTemperature => "core.command.set_chamber_target_temp",
        _ => throw new ArgumentOutOfRangeException(nameof(verb)),
    };

    /// <summary>
    /// Submits one printer-control command exactly once. Timeouts and transport failures surface as
    /// <see cref="PrusaConnectLocalFailureKind.Unreachable"/>; HTTP statuses are returned to the
    /// caller for classification. Never retries.
    /// </summary>
    public Task<PclCommandResponse> SendControlCommandAsync(
        Uri commandsUri,
        PrusaConnectLocalControlVerb verb,
        IReadOnlyDictionary<string, string>? args,
        string idempotencyKey,
        string? bearerToken,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commandsUri);
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        string body = JsonSerializer.Serialize(
            new PclPrinterCommand
            {
                Verb = ControlVerbName(verb),
                Key = idempotencyKey,
                Args = args is { Count: > 0 } ? new Dictionary<string, string>(args, StringComparer.Ordinal) : null,
            },
            PclJson.Options);
        return WithRequestTimeoutAsync(token => SendCommandCoreAsync(commandsUri, body, bearerToken, token), ct);
    }

    /// <summary>
    /// Submits <c>core.command.start_print</c> for one printer path exactly once, under
    /// <paramref name="timeout"/>. Timeouts and transport failures surface as
    /// <see cref="PrusaConnectLocalFailureKind.Unreachable"/>; HTTP statuses are returned to the
    /// caller for classification. Never retries.
    /// </summary>
    public Task<PclCommandResponse> SendStartPrintCommandAsync(
        Uri commandsUri,
        string path,
        string idempotencyKey,
        string? bearerToken,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(commandsUri);
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentException.ThrowIfNullOrEmpty(idempotencyKey);
        string body = JsonSerializer.Serialize(
            new PclPrinterCommand
            {
                Verb = StartPrintVerb,
                Key = idempotencyKey,
                Args = new Dictionary<string, string>(StringComparer.Ordinal) { ["path"] = path },
            },
            PclJson.Options);
        return WithTimeoutAsync(token => SendCommandCoreAsync(commandsUri, body, bearerToken, token), timeout, ct);
    }

    /// <summary>
    /// Streams <paramref name="length"/> bytes of <paramref name="content"/> to printer storage once,
    /// under <paramref name="timeout"/>. The upload cannot start a print. Timeouts and transport
    /// failures surface as <see cref="PrusaConnectLocalFailureKind.Unreachable"/>; HTTP statuses are
    /// returned to the caller for classification. The caller keeps ownership of <paramref name="content"/>.
    /// </summary>
    public Task<PclUploadResponse> UploadFileContentAsync(
        Uri fileContentUri,
        Stream content,
        long length,
        string? bearerToken,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileContentUri);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return WithTimeoutAsync(token => UploadFileContentCoreAsync(fileContentUri, content, length, bearerToken, token), timeout, ct);
    }

    /// <summary>
    /// Streams <paramref name="length"/> bytes of <paramref name="content"/> into a server storage as
    /// a temporary copy once, under <paramref name="timeout"/>. Nothing reaches the printer. Timeouts
    /// and transport failures surface as <see cref="PrusaConnectLocalFailureKind.Unreachable"/>; HTTP
    /// statuses are returned to the caller. The caller keeps ownership of <paramref name="content"/>.
    /// </summary>
    public Task<PclStorageUploadResponse> UploadToServerStorageAsync(
        Uri storageContentUri,
        Stream content,
        long length,
        string? bearerToken,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(storageContentUri);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        return WithTimeoutAsync(
            async token =>
            {
                using HttpRequestMessage request = CreateRequest(HttpMethod.Put, storageContentUri, bearerToken);
                request.Content = new StreamContent(new NonOwningStream(content));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                request.Content.Headers.ContentLength = length;
                (HttpStatusCode status, PclSavedObject? result, PclProblem? problem) =
                    await SendForJsonAnswerAsync<PclSavedObject>(request, token).ConfigureAwait(false);
                return new PclStorageUploadResponse(status, result, problem);
            },
            timeout,
            ct);
    }

    /// <summary>
    /// Asks the server once to send a file it holds to the printer (<c>send-device-file</c>), under
    /// <paramref name="timeout"/>. The server answers when the transfer ends; the transfer cannot
    /// start a print. Timeouts and transport failures surface as
    /// <see cref="PrusaConnectLocalFailureKind.Unreachable"/>; HTTP statuses are returned to the caller.
    /// </summary>
    public Task<PclUploadResponse> SendDeviceFileAsync(
        Uri sendDeviceFileUri,
        PclDeviceUpload upload,
        string? bearerToken,
        TimeSpan timeout,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sendDeviceFileUri);
        ArgumentNullException.ThrowIfNull(upload);
        string body = JsonSerializer.Serialize(upload, PclJson.Options);
        return WithTimeoutAsync(
            async token =>
            {
                using HttpRequestMessage request = CreateRequest(HttpMethod.Post, sendDeviceFileUri, bearerToken);
                request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
                (HttpStatusCode status, PclSendFileResult? result, PclProblem? problem) =
                    await SendForJsonAnswerAsync<PclSendFileResult>(request, token).ConfigureAwait(false);
                return new PclUploadResponse(status, result, problem);
            },
            timeout,
            ct);
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, Uri uri, string? bearerToken)
    {
        HttpRequestMessage request = new(method, uri);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        return request;
    }

    /// <summary>Sends a write once; a 200 body is parsed best-effort, any other status yields its problem document.</summary>
    private async Task<(HttpStatusCode Status, T? Result, PclProblem? Problem)> SendForJsonAnswerAsync<T>(
        HttpRequestMessage request,
        CancellationToken ct)
        where T : class
    {
        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            PclProblem? problem = await TryReadProblemDocumentAsync(response, ct).ConfigureAwait(false);
            return (response.StatusCode, null, problem);
        }

        byte[] body = await ReadBoundedAsync(response.Content, MaxJsonBytes, ct).ConfigureAwait(false);
        try
        {
            return (response.StatusCode, JsonSerializer.Deserialize<T>(body, PclJson.Options), null);
        }
        catch (JsonException)
        {
            return (response.StatusCode, null, null);
        }
    }

    private async Task<PclUploadResponse> UploadFileContentCoreAsync(
        Uri fileContentUri,
        Stream content,
        long length,
        string? bearerToken,
        CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Put, fileContentUri);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        request.Content = new StreamContent(new NonOwningStream(content));
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = length;
        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            PclProblem? problem = await TryReadProblemDocumentAsync(response, ct).ConfigureAwait(false);
            return new PclUploadResponse(response.StatusCode, null, problem);
        }

        byte[] body = await ReadBoundedAsync(response.Content, MaxJsonBytes, ct).ConfigureAwait(false);
        PclSendFileResult? result;
        try
        {
            result = JsonSerializer.Deserialize<PclSendFileResult>(body, PclJson.Options);
        }
        catch (JsonException)
        {
            result = null;
        }

        return new PclUploadResponse(response.StatusCode, result, null);
    }

    private async Task<PclCommandResponse> SendCommandCoreAsync(
        Uri commandsUri,
        string body,
        string? bearerToken,
        CancellationToken ct)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, commandsUri);
        request.Headers.Accept.ParseAdd("application/json");
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        using HttpResponseMessage response = await _httpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            PclProblem? problem = await TryReadProblemDocumentAsync(response, ct).ConfigureAwait(false);
            return new PclCommandResponse(response.StatusCode, null, problem);
        }

        byte[] content = await ReadBoundedAsync(response.Content, MaxJsonBytes, ct).ConfigureAwait(false);
        PclPrinterResult? result;
        try
        {
            result = JsonSerializer.Deserialize<PclPrinterResult>(content, PclJson.Options);
        }
        catch (JsonException)
        {
            result = null;
        }

        return new PclCommandResponse(response.StatusCode, result, null);
    }

    /// <summary>Fetches and deserializes a JSON document with bounded size.</summary>
    public Task<T> GetJsonAsync<T>(Uri uri, string? bearerToken, CancellationToken ct)
        where T : class =>
        WithRequestTimeoutAsync(token => GetJsonCoreAsync<T>(uri, bearerToken, token), ct);

    /// <summary>Fetches and deserializes a JSON document with bounded size under an explicit deadline.</summary>
    public Task<T> GetJsonAsync<T>(Uri uri, string? bearerToken, TimeSpan timeout, CancellationToken ct)
        where T : class =>
        WithTimeoutAsync(token => GetJsonCoreAsync<T>(uri, bearerToken, token), timeout, ct);

    /// <summary>
    /// Runs a non-streaming request (send and body read) under one deadline. Expiry of the
    /// deadline is reported as an <see cref="PrusaConnectLocalFailureKind.Unreachable"/> failure;
    /// cancellation of <paramref name="ct"/> propagates unchanged.
    /// </summary>
    public Task<T> WithRequestTimeoutAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct) =>
        WithTimeoutAsync(operation, RequestTimeout, ct);

    /// <summary>
    /// Runs a request under an explicit deadline, with the same failure mapping as
    /// <see cref="WithRequestTimeoutAsync{T}"/>.
    /// </summary>
    public async Task<T> WithTimeoutAsync<T>(Func<CancellationToken, Task<T>> operation, TimeSpan timeout, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            return await operation(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Unreachable, null, "Request timed out.", innerException: ex);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException && ex is not PrusaConnectLocalApiException)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Unreachable, null, "Server unreachable.", innerException: ex);
        }
    }

    private async Task<T> GetJsonCoreAsync<T>(Uri uri, string? bearerToken, CancellationToken ct)
        where T : class
    {
        using HttpResponseMessage response = await SendGetAsync(
            uri, bearerToken, "application/json", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        await EnsureSuccessAsync(response, ct).ConfigureAwait(false);

        byte[] body = await ReadBoundedAsync(response.Content, MaxJsonBytes, ct).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<T>(body, PclJson.Options)
                ?? throw new PrusaConnectLocalApiException(
                    PrusaConnectLocalFailureKind.Protocol, response.StatusCode, "Empty JSON response.");
        }
        catch (JsonException ex)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Protocol, response.StatusCode, "Malformed JSON response.", innerException: ex);
        }
    }

    /// <summary>
    /// Sends a GET request. This is the single request factory for the backend.
    /// </summary>
    public async Task<HttpResponseMessage> SendGetAsync(
        Uri uri,
        string? bearerToken,
        string accept,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        string? lastEventId = null)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, uri);
        request.Headers.Accept.ParseAdd(accept);
        if (!string.IsNullOrEmpty(bearerToken))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }

        if (!string.IsNullOrEmpty(lastEventId))
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        try
        {
            return await _httpClient.SendAsync(request, completionOption, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Unreachable, null, "Request timed out.", innerException: ex);
        }
        catch (HttpRequestException ex)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Unreachable, null, "Server unreachable.", innerException: ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Unreachable, null, "Server unreachable.", innerException: ex);
        }
    }

    /// <summary>Throws a typed failure for a non-success response.</summary>
    public static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        PclProblem? problem = await TryReadProblemDocumentAsync(response, ct).ConfigureAwait(false);
        HttpStatusCode status = response.StatusCode;
        PrusaConnectLocalFailureKind kind = Classify(status);
        throw new PrusaConnectLocalApiException(
            kind,
            status,
            string.Create(CultureInfo.InvariantCulture, $"Prusa Connect Local returned HTTP {(int)status}."),
            problem?.Title,
            problem?.Detail)
        {
            ProblemCode = problem?.Code,
        };
    }

    /// <summary>Maps an HTTP status to a failure kind.</summary>
    public static PrusaConnectLocalFailureKind Classify(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => PrusaConnectLocalFailureKind.Auth,
        HttpStatusCode.NotFound or HttpStatusCode.Gone => PrusaConnectLocalFailureKind.NotFound,
        HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => PrusaConnectLocalFailureKind.Unreachable,
        _ when (int)status >= 500 => PrusaConnectLocalFailureKind.Unreachable,
        _ => PrusaConnectLocalFailureKind.Protocol,
    };

    /// <summary>Reads a response body up to a size limit.</summary>
    public static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength is long declared && declared > maxBytes)
        {
            throw new PrusaConnectLocalApiException(
                PrusaConnectLocalFailureKind.Protocol, null, "Response body exceeds the configured limit.");
        }

        Stream stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using (stream.ConfigureAwait(false))
        {
            using MemoryStream buffer = new();
            byte[] chunk = new byte[81920];
            while (true)
            {
                int read = await stream.ReadAsync(chunk, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                if (buffer.Length + read > maxBytes)
                {
                    throw new PrusaConnectLocalApiException(
                        PrusaConnectLocalFailureKind.Protocol, null, "Response body exceeds the configured limit.");
                }

                await buffer.WriteAsync(chunk.AsMemory(0, read), ct).ConfigureAwait(false);
            }

            return buffer.ToArray();
        }
    }

    private static async Task<PclProblem?> TryReadProblemDocumentAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            // A definitive status has already arrived, so its body is best-effort and bounded.
            using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(ProblemReadBudget);
            byte[] body = await ReadBoundedAsync(response.Content, MaxProblemBytes, budget.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<PclProblem>(body, PclJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or PrusaConnectLocalApiException or IOException or HttpRequestException or OperationCanceledException)
        {
            return null;
        }
    }
}

/// <summary>A read-only pass-through that leaves the wrapped stream open when disposed.</summary>
internal sealed class NonOwningStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        inner.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
