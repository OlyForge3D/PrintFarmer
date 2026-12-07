using Farm.Infrastructure.Network;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Configuration;

namespace Farm.Infrastructure.Services.FailureDetection;

/// <summary>Vet and pin UI-selected destinations for both health and classification requests.</summary>
public sealed class PrintGuardEgressHandler(IEgressGuard guard, IConfiguration configuration) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Uri destination = request.RequestUri ?? throw new HttpRequestException("Missing PrintGuard destination.");
        string? deploymentUrl = configuration[$"{PrintGuardShadowSettings.SectionName}:ApiUrl"];

        // The operator-provided deployment destination was already trusted, including local sidecars.
        if (!PrintGuardShadowSettings.TryGetServiceRoot(deploymentUrl, out Uri? trusted)
            || trusted is null || !new Uri(trusted.AbsoluteUri.TrimEnd('/') + "/").IsBaseOf(destination))
        {
            EgressCheckResult result = await guard.CheckAsync(destination.AbsoluteUri, cancellationToken);
            if (!result.IsAllowed || result.ResolvedAddress is null)
            {
                throw new HttpRequestException("PrintGuard destination is not allowed or could not be resolved.");
            }

            request.Headers.Host = destination.Authority;
            request.RequestUri = EgressGuard.CreatePinnedUri(destination, result.ResolvedAddress);
        }

        return await base.SendAsync(request, cancellationToken);
    }
}
