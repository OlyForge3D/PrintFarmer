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
}

/// <summary>
/// Low-level, GET-only transport for the Prusa Connect Local HTTP API.
/// </summary>
/// <remarks>
/// Every request is created by <see cref="SendGetAsync"/>, which only ever constructs
/// <see cref="HttpMethod.Get"/> messages; there is intentionally no code path that can send
/// another verb. The bearer token is attached only when supplied and is never logged.
/// The transport borrows the injected (vetted egress) client and owns no disposable state.
/// </remarks>
internal sealed class PrusaConnectLocalApi
{
    /// <summary>Maximum JSON response body accepted.</summary>
    public const int MaxJsonBytes = 4 * 1024 * 1024;

    /// <summary>Telemetry event type carried on the event stream.</summary>
    public const string TelemetryEventType = "com.prusa.connect.device.telemetry.sampled";

    private const int MaxProblemBytes = 16 * 1024;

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

    /// <summary>Fetches and deserializes a JSON document with bounded size.</summary>
    public Task<T> GetJsonAsync<T>(Uri uri, string? bearerToken, CancellationToken ct)
        where T : class =>
        WithRequestTimeoutAsync(token => GetJsonCoreAsync<T>(uri, bearerToken, token), ct);

    /// <summary>
    /// Runs a non-streaming request (send and body read) under one deadline. Expiry of the
    /// deadline is reported as an <see cref="PrusaConnectLocalFailureKind.Unreachable"/> failure;
    /// cancellation of <paramref name="ct"/> propagates unchanged.
    /// </summary>
    public async Task<T> WithRequestTimeoutAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            return await operation(timeout.Token).ConfigureAwait(false);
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

        (string? title, string? detail) = await TryReadProblemAsync(response, ct).ConfigureAwait(false);
        HttpStatusCode status = response.StatusCode;
        PrusaConnectLocalFailureKind kind = Classify(status);
        throw new PrusaConnectLocalApiException(
            kind,
            status,
            string.Create(CultureInfo.InvariantCulture, $"Prusa Connect Local returned HTTP {(int)status}."),
            title,
            detail);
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

    private static async Task<(string? Title, string? Detail)> TryReadProblemAsync(
        HttpResponseMessage response,
        CancellationToken ct)
    {
        string? mediaType = response.Content.Headers.ContentType?.MediaType;
        if (!string.Equals(mediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase))
        {
            return (null, null);
        }

        try
        {
            byte[] body = await ReadBoundedAsync(response.Content, MaxProblemBytes, ct).ConfigureAwait(false);
            PclProblem? problem = JsonSerializer.Deserialize<PclProblem>(body, PclJson.Options);
            return (problem?.Title, problem?.Detail);
        }
        catch (Exception ex) when (ex is JsonException or PrusaConnectLocalApiException or IOException or HttpRequestException)
        {
            return (null, null);
        }
    }
}
