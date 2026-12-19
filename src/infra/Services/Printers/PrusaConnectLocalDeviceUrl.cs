using System.Diagnostics.CodeAnalysis;

namespace Farm.Infrastructure.Services.Printers;

/// <summary>
/// Encodes and decodes the Prusa Connect Local device identity stored in a printer's server URL.
/// </summary>
/// <remarks>
/// One PrintFarmer printer maps to exactly one Prusa Connect Local device, so the configured URL
/// is <c>http(s)://host[:port]/api/v1/devices/{device-uuid}</c>. Parsing is deliberately strict:
/// only http/https, no embedded credentials, no query or fragment, and a canonical UUID as the
/// final segment. Anything else is rejected so a malformed URL can never address another path.
/// </remarks>
public static class PrusaConnectLocalDeviceUrl
{
    /// <summary>The API path prefix that precedes the device UUID.</summary>
    public const string DevicePathPrefix = "/api/v1/devices/";

    /// <summary>
    /// Parses a configured device URL into the server origin and device identifier.
    /// </summary>
    /// <param name="url">The configured printer server/backend URL.</param>
    /// <param name="origin">The server origin (scheme, host and port, with a trailing slash).</param>
    /// <param name="deviceId">The device UUID.</param>
    /// <returns><c>true</c> when the URL is a valid device URL.</returns>
    public static bool TryParse(
        string? url,
        [NotNullWhen(true)] out Uri? origin,
        out Guid deviceId)
    {
        origin = null;
        deviceId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(url) ||
            !Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
        {
            return false;
        }

        return TryParse(uri, out origin, out deviceId);
    }

    /// <summary>
    /// Parses a configured device URI into the server origin and device identifier.
    /// </summary>
    /// <param name="uri">The configured printer URI.</param>
    /// <param name="origin">The server origin (scheme, host and port, with a trailing slash).</param>
    /// <param name="deviceId">The device UUID.</param>
    /// <returns><c>true</c> when the URI is a valid device URI.</returns>
    public static bool TryParse(
        Uri? uri,
        [NotNullWhen(true)] out Uri? origin,
        out Guid deviceId)
    {
        origin = null;
        deviceId = Guid.Empty;
        if (uri is null ||
            !uri.IsAbsoluteUri ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            string.IsNullOrEmpty(uri.Host))
        {
            return false;
        }

        string path = uri.AbsolutePath;
        if (path.EndsWith('/'))
        {
            path = path[..^1];
        }

        if (!path.StartsWith(DevicePathPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        string segment = path[DevicePathPrefix.Length..];
        if (!Guid.TryParseExact(segment, "D", out Guid parsed) || parsed == Guid.Empty)
        {
            return false;
        }

        origin = new UriBuilder(uri.Scheme, uri.Host, uri.Port).Uri;
        deviceId = parsed;
        return true;
    }

    /// <summary>
    /// Builds the canonical device URL for a server origin and device identifier.
    /// </summary>
    /// <param name="origin">The Prusa Connect Local server origin.</param>
    /// <param name="deviceId">The device UUID.</param>
    /// <returns>The canonical device URL.</returns>
    public static string Build(Uri origin, Guid deviceId)
    {
        ArgumentNullException.ThrowIfNull(origin);
        if (deviceId == Guid.Empty)
        {
            throw new ArgumentException("A device identifier is required.", nameof(deviceId));
        }

        var builder = new UriBuilder(origin.Scheme, origin.Host, origin.Port)
        {
            Path = DevicePathPrefix + deviceId.ToString("D"),
        };
        return builder.Uri.ToString();
    }
}
