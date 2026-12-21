using Farm.Infrastructure.Services.Security;
using Farm.Web.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Farm.Web.Api.Tests.Health;

public sealed class CredentialEncryptionHealthCheckTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    public async Task CheckHealthAsync_ValuesNeedAttention_IsDegradedWithoutCounts(int unreadable, int failed)
    {
        SensitiveDataBackfillStatus status = new();
        status.RecordCompleted(new SensitiveDataBackfillResult(Protected: 2, AlreadyProtected: 5, Unreadable: unreadable, Changed: 0, Failed: failed));

        HealthCheckResult result = await new CredentialEncryptionHealthCheck(status).CheckHealthAsync(new());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().NotMatchRegex("[0-9]", "the anonymous /health output must not disclose credential counts");
        result.Data.Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["completed"] = true,
            ["needsAttention"] = true,
        });
    }

    [Fact]
    public async Task CheckHealthAsync_AllReadable_IsHealthy()
    {
        SensitiveDataBackfillStatus status = new();
        status.RecordCompleted(new SensitiveDataBackfillResult(Protected: 0, AlreadyProtected: 3, Unreadable: 0, Changed: 0));

        HealthCheckResult result = await new CredentialEncryptionHealthCheck(status).CheckHealthAsync(new());

        result.Status.Should().Be(HealthStatus.Healthy);
    }

    [Fact]
    public async Task CheckHealthAsync_BackfillFailed_IsDegraded()
    {
        SensitiveDataBackfillStatus status = new();
        status.RecordFailed();

        HealthCheckResult result = await new CredentialEncryptionHealthCheck(status).CheckHealthAsync(new());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Data["completed"].Should().Be(false);
    }

    [Fact]
    public async Task CheckHealthAsync_BackfillNeverRan_IsDegraded()
    {
        HealthCheckResult result = await new CredentialEncryptionHealthCheck(new SensitiveDataBackfillStatus()).CheckHealthAsync(new());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Data["completed"].Should().Be(false);
    }
}
