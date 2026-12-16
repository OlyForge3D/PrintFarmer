using Farm.Infrastructure.Logging;
using Farm.Infrastructure.Normalization;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// Manages go2rtc stream registration via its REST API.
/// Streams are keyed by Camera.Id for stable identification.
/// </summary>
public class Go2RtcService : IGo2RtcService
{
    private readonly ISettingsService _settingsService;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<Go2RtcService> _logger;

    public Go2RtcService(
        ISettingsService settingsService,
        IHttpClientFactory httpClientFactory,
        ILogger<Go2RtcService> logger)
    {
        _settingsService = settingsService;
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    public bool IsEnabled
    {
        get
        {
            Go2RtcSettings? settings = _settingsService.Get<Go2RtcSettings>();
            return settings is { Enabled: true } && !string.IsNullOrWhiteSpace(settings.BaseUrl);
        }
    }

    public string? GetSnapshotUrl(Guid cameraId)
    {
        Go2RtcSettings? settings = _settingsService.Get<Go2RtcSettings>();
        if (settings is not { Enabled: true } || string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            return null;
        }

        string baseUrl = settings.BaseUrl.TrimEnd('/');
        return $"{baseUrl}/api/frame.jpeg?src={cameraId}";
    }

    /// <summary>
    /// Whether <paramref name="snapshotUrl"/> is the snapshot URL this service derives for the camera
    /// (see <see cref="GetSnapshotUrl"/>), whatever relay address it was derived from.
    /// </summary>
    internal static bool IsRelaySnapshotUrl(string? snapshotUrl, Guid cameraId) =>
        snapshotUrl is not null
        && snapshotUrl.EndsWith($"/api/frame.jpeg?src={cameraId}", StringComparison.OrdinalIgnoreCase);

    public async Task<RelayRegistration> AddStreamAsync(Guid cameraId, string rtspUrl, CancellationToken ct)
    {
        Go2RtcSettings? settings = _settingsService.Get<Go2RtcSettings>();
        if (settings is not { Enabled: true } || string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            _logger.LogDebug("[go2rtc] Disabled — skipping stream add for camera {CameraId}", cameraId);
            return new(false, null);
        }

        if (!CameraUrlValidator.IsUrlSafeForProbing(rtspUrl))
        {
            _logger.LogWarning("[go2rtc] Blocked unsafe RTSP URL for camera {CameraId}", cameraId);
            return new(false, null);
        }

        string baseUrl = settings.BaseUrl.TrimEnd('/');
        string streamName = cameraId.ToString();
        bool attempted = false;

        try
        {
            using HttpClient client = _httpClientFactory.CreateClient("go2rtc");

            // go2rtc reads the source from the "src" query parameter (the body is ignored). PATCH
            // keeps the source in memory only; PUT would also write it, credentials included, to
            // go2rtc's config file. The URL carries the credentials, so the named client has its
            // request logging removed and telemetry redacts "src" (see TelemetryStartup).
            string url = $"{baseUrl}/api/streams?name={Uri.EscapeDataString(streamName)}&src={Uri.EscapeDataString(rtspUrl)}";
            using var request = new HttpRequestMessage(HttpMethod.Patch, url);

            attempted = true;
            using HttpResponseMessage response = await client.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();

            string snapshotUrl = $"{baseUrl}/api/frame.jpeg?src={streamName}";
            _logger.LogInformation(
                "[go2rtc] Registered stream {StreamName} → {RtspUrl}, snapshot: {SnapshotUrl}",
                streamName, LogSanitizer.Sanitize(RedactUserInfo(rtspUrl)), snapshotUrl);

            return new(true, snapshotUrl);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[go2rtc] Failed to add stream {StreamName} for {RtspUrl}", streamName, LogSanitizer.Sanitize(RedactUserInfo(rtspUrl)));
            return new(attempted, null);
        }
    }

    public async Task<bool> RemoveStreamAsync(Guid cameraId, CancellationToken ct)
    {
        Go2RtcSettings? settings = _settingsService.Get<Go2RtcSettings>();
        if (settings is null || string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            _logger.LogWarning("[go2rtc] Cannot confirm stream removal for camera {CameraId}: relay address is not configured", cameraId);
            return false;
        }

        string baseUrl = settings.BaseUrl.TrimEnd('/');
        string streamName = cameraId.ToString();

        try
        {
            using HttpClient client = _httpClientFactory.CreateClient("go2rtc");
            string url = $"{baseUrl}/api/streams?src={streamName}";
            using HttpResponseMessage response = await client.DeleteAsync(url, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("[go2rtc] Failed to remove stream {StreamName}: HTTP {StatusCode}", streamName, (int)response.StatusCode);
                return false;
            }

            _logger.LogInformation("[go2rtc] Removed stream {StreamName}", streamName);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[go2rtc] Failed to remove stream {StreamName}", streamName);
            return false;
        }
    }

    /// <summary>
    /// Strips any embedded userinfo (e.g. "user:pass@") from an RTSP URL before it is written to logs,
    /// since RTSP URLs may carry camera credentials.
    /// </summary>
    /// <remarks>
    /// Delegates to <see cref="UrlCredentialRedactor.Redact"/> rather than parsing with
    /// <see cref="Uri"/> directly: a scheme-less RTSP host string parses as an opaque URI with
    /// empty <see cref="Uri.UserInfo"/>, letting a password fall through unredacted — the same
    /// credential-leak pattern fixed for the Spoolman log call sites (issue #2316).
    /// </remarks>
    private static string? RedactUserInfo(string url) => UrlCredentialRedactor.Redact(url);
}
