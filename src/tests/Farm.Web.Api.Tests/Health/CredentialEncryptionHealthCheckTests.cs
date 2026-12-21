using Farm.Infrastructure.Services.Security;
using Farm.Web.Api.Health;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Farm.Web.Api.Tests.Health;

public sealed class CredentialEncryptionHealthCheckTests
{
    [Fact]
    public async Task CheckHealthAsync_UnreadableCredentials_IsDegradedWithCountsOnly()
    {
        SensitiveDataBackfillStatus status = new();
        status.RecordCompleted(new SensitiveDataBackfillResult(Protected: 2, AlreadyProtected: 5, Unreadable: 1, Changed: 0));

        HealthCheckResult result = await new CredentialEncryptionHealthCheck(status).CheckHealthAsync(new());

        result.Status.Should().Be(HealthStatus.Degraded);
        result.Description.Should().Contain("1 stored credential");
        result.Data.Should().BeEquivalentTo(new Dictionary<string, object>
        {
            ["completed"] = true,
            ["protectedAtStartup"] = 2,
            ["unreadable"] = 1,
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
}
