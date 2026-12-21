using Farm.Infrastructure.Services.Security;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Farm.Web.Api.Health;

/// <summary>
/// Reports whether stored printer credentials and webhook secrets are protected at rest.
/// The /health endpoint is anonymous, so output carries status flags only; counts go to the startup log.
/// </summary>
public sealed class CredentialEncryptionHealthCheck(SensitiveDataBackfillStatus status) : IHealthCheck
{
    public const string Name = "credential-encryption";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        SensitiveDataBackfillSnapshot? snapshot = status.Current;
        if (snapshot?.Result is not { } result)
        {
            return Task.FromResult(HealthCheckResult.Degraded(
                "Stored credential encryption check has not completed; see startup logs",
                data: new Dictionary<string, object> { ["completed"] = false }));
        }

        Dictionary<string, object> data = new()
        {
            ["completed"] = true,
            ["needsAttention"] = result.NeedsAttention,
        };

        return Task.FromResult(result.NeedsAttention
            ? HealthCheckResult.Degraded(
                "Some stored printer or webhook credentials could not be encrypted or decrypted; see startup logs, re-enter them, then restart PrintFarmer to re-check",
                data: data)
            : HealthCheckResult.Healthy("Stored credentials are encrypted", data));
    }
}
