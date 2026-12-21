using Farm.Infrastructure.Services.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Farm.Web.Api.Health;

/// <summary>
/// Reports whether stored printer credentials and webhook secrets are protected at rest.
/// Exposes counts only, never values.
/// </summary>
public sealed class CredentialEncryptionHealthCheck(SensitiveDataBackfillStatus status) : IHealthCheck
{
    public const string Name = "credential-encryption";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        SensitiveDataBackfillSnapshot? snapshot = status.Current;
        if (snapshot is null)
        {
            return Task.FromResult(HealthCheckResult.Healthy("Credential encryption check has not run"));
        }

        if (snapshot.Failed || snapshot.Result is null)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Stored credential encryption check did not complete",
                data: new Dictionary<string, object> { ["completed"] = false }));
        }

        SensitiveDataBackfillResult result = snapshot.Result;
        Dictionary<string, object> data = new()
        {
            ["completed"] = true,
            ["protectedAtStartup"] = result.Protected,
            ["unreadable"] = result.Unreadable,
        };

        return Task.FromResult(result.Unreadable > 0
            ? HealthCheckResult.Degraded(
                $"{result.Unreadable} stored credential(s) cannot be decrypted; re-enter them",
                data: data)
            : HealthCheckResult.Healthy("Stored credentials are encrypted", data));
    }
}
