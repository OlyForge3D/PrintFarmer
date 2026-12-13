using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Farm.Infrastructure.Settings;

/// <summary>
/// Configuration for the optional, separately hosted PrintGuard failure-detection provider.
/// </summary>
[AppSetting(StorageKey)]
public sealed class PrintGuardShadowSettings : IAppSetting, IValidatableSetting
{
    public const string SectionName = "PrintGuardShadow";
    public const string StorageKey = "PrintGuard";

    public static string SectionKey => StorageKey;

    [JsonRequired]
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonRequired]
    [JsonPropertyName("apiUrl")]
    public string ApiUrl { get; set; } = string.Empty;

    [JsonIgnore]
    public string? ApiToken { get; set; }

    [JsonIgnore]
    public string? ConfigurationError { get; init; }

    [JsonPropertyName("encryptedApiToken")]
    public string? EncryptedApiToken { get; set; }

    [JsonRequired]
    [JsonPropertyName("requestTimeoutSeconds")]
    public int RequestTimeoutSeconds { get; set; } = 5;

    [JsonRequired]
    [JsonPropertyName("captureTimeoutSeconds")]
    public int CaptureTimeoutSeconds { get; set; } = 5;

    public static bool TryGetServiceRoot(string? url, out Uri? uri) =>
        Uri.TryCreate(url, UriKind.Absolute, out uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo)
        && string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment);

    public void Validate()
    {
        if (ApiUrl is null || ((Enabled || ApiUrl.Length > 0) && !TryGetServiceRoot(ApiUrl, out _)))
        {
            throw new ValidationException("Enter an absolute HTTP or HTTPS service URL without credentials, a query, or a fragment.");
        }

        if (RequestTimeoutSeconds is < 1 or > 60 || CaptureTimeoutSeconds is < 1 or > 60)
        {
            throw new ValidationException("PrintGuard request and capture timeouts must be between 1 and 60 seconds.");
        }
    }

    internal static PrintGuardShadowSettings ReadStored(string? json)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<PrintGuardShadowSettings>(json ?? string.Empty)
                ?? throw new JsonException();
            settings.Validate();
            return settings;
        }
        catch (Exception ex) when (ex is JsonException or ValidationException)
        {
            // Never fall back to a different destination/credential or prevent Obico from loading.
            return new() { ConfigurationError = "Stored PrintGuard configuration is unreadable. Restore the settings row from backup." };
        }
    }

    /// <summary>
    /// Validates the endpoint and timeouts without preventing other failure-detection providers from starting.
    /// </summary>
    public bool TryGetClassificationEndpoint(out Uri? endpoint)
    {
        endpoint = null;
        if (ConfigurationError is not null
            || !TryGetServiceRoot(ApiUrl, out Uri? baseUri) || baseUri is null
            || RequestTimeoutSeconds is < 1 or > 60
            || CaptureTimeoutSeconds is < 1 or > 60)
        {
            return false;
        }

        endpoint = new Uri($"{baseUri.AbsoluteUri.TrimEnd('/')}/api/v1/classify", UriKind.Absolute);
        return true;
    }
}
