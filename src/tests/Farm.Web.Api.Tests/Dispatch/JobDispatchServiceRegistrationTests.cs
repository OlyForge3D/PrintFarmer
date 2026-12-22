using Farm.Infrastructure.Services.Queue.Dispatch;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Dispatch;

/// <summary>
/// Issue #3642: bed-clear confirmed dispatch scoring is an explicit DI dependency of
/// <see cref="JobDispatchService"/>, so a missing registration fails at resolution rather
/// than at dispatch time.
/// </summary>
public class JobDispatchServiceRegistrationTests(CustomWebApplicationFactory factory)
    : IClassFixture<CustomWebApplicationFactory>
{
    [Fact]
    public void ApiContainer_ResolvesJobDispatchServiceWithBedClearConfirmedScorer()
    {
        using IServiceScope scope = factory.Services.CreateScope();

        scope.ServiceProvider.GetRequiredService<IBedClearConfirmedDispatchScorer>()
            .Should().BeOfType<DispatchScorer>();
        scope.ServiceProvider.GetRequiredService<IJobDispatchService>()
            .Should().BeOfType<JobDispatchService>();
    }
}
