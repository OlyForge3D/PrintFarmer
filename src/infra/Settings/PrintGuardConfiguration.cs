using System.ComponentModel.DataAnnotations;
using Farm.Infrastructure.Services.Security;
using Microsoft.Extensions.Options;

namespace Farm.Infrastructure.Settings;

/// <summary>Resolves one consistent settings revision per request or monitoring cycle.</summary>
public sealed class PrintGuardConfiguration(
    ISettingsService settings, IOptionsMonitor<PrintGuardShadowSettings> deployment, ISensitiveDataProtector protector)
{
    public const string TokenMask = "********";

    public (PrintGuardShadowSettings Value, string Revision) Read()
    {
        SettingsSectionSnapshot snapshot = settings.GetSectionSnapshot(PrintGuardShadowSettings.StorageKey);
        return (snapshot.RowVersion == SettingsSectionSnapshot.AbsentRowVersion
            ? deployment.CurrentValue
            : (PrintGuardShadowSettings)snapshot.Value, snapshot.RowVersion);
    }

    public PrintGuardShadowSettings Effective()
    {
        var (value, _) = Read();
        if (!value.Enabled || string.IsNullOrEmpty(value.EncryptedApiToken))
        {
            return value;
        }

        string? token = protector.Unprotect(value.EncryptedApiToken);

        // The shared protector supports legacy plaintext. This section never stored plaintext.
        bool unreadable = string.IsNullOrEmpty(token) || token == value.EncryptedApiToken;
        return new PrintGuardShadowSettings
        {
            Enabled = value.Enabled,
            ApiUrl = value.ApiUrl,
            ApiToken = unreadable ? null : token,
            ConfigurationError = unreadable ? "Cannot decrypt the PrintGuard API token. Replace it in Failure Detection settings." : null,
            RequestTimeoutSeconds = value.RequestTimeoutSeconds,
            CaptureTimeoutSeconds = value.CaptureTimeoutSeconds,
        };
    }

    public async Task<SettingsSectionSnapshot> SaveAsync(PrintGuardShadowSettings next, string? token, string revision, CancellationToken ct)
    {
        next.Validate();
        var (current, currentRevision) = Read();
        if (current.ConfigurationError is not null)
        {
            throw new ValidationException(current.ConfigurationError);
        }

        if (currentRevision != revision)
        {
            throw new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException();
        }

        if (token is null or TokenMask)
        {
            if (HasToken(current) && !string.Equals(current.ApiUrl.TrimEnd('/'), next.ApiUrl.TrimEnd('/'), StringComparison.Ordinal))
            {
                throw new ValidationException("Replace or clear the API token when changing the PrintGuard service URL.");
            }

            next.EncryptedApiToken = current.EncryptedApiToken;
            token = current.ApiToken;
        }

        if (!string.IsNullOrEmpty(token))
        {
            if (token.Any(c => c is < '!' or > '~'))
            {
                throw new ValidationException("The PrintGuard API token cannot contain whitespace or non-printable characters.");
            }

            next.EncryptedApiToken = protector.Protect(token);
            if (string.IsNullOrEmpty(next.EncryptedApiToken) || next.EncryptedApiToken == token)
            {
                throw new InvalidOperationException("Cannot protect the PrintGuard API token.");
            }
        }

        return await settings.SaveWithConcurrencyCheckAsync(next, revision, ct);
    }

    public static bool HasToken(PrintGuardShadowSettings settings) =>
        !string.IsNullOrEmpty(settings.EncryptedApiToken) || !string.IsNullOrEmpty(settings.ApiToken);
}
