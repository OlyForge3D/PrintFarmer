using Farm.Backend.Plugin.Core;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// Plugin descriptor for the Prusa Connect Local backend.
/// </summary>
/// <remarks>
/// The client monitors printers, sends pause/resume/stop, and dispatches PrintFarmer queue jobs by
/// uploading G-code and sending one start command. Camera support reads snapshots from cameras the
/// server already associates with the device; it adds no setup, pairing or live view. The advertised
/// <see cref="TelemetryCadence"/> matches the telemetry service: device state is refreshed at
/// least every 30 seconds (every 5 seconds while the event stream is down), so observations older
/// than 60 seconds fail physical-dispatch freshness gates closed.
/// </remarks>
public class PrusaConnectLocalBackendPlugin : IExtendedBackendPlugin
{
    /// <summary>The configuration section name.</summary>
    public const string ConfigurationSection = "PrusaConnectLocal";

    /// <inheritdoc />
    public string BackendType => "prusaconnectlocal";

    /// <inheritdoc />
    public string DisplayName => "Prusa Connect Local";

    /// <inheritdoc />
    public string Description => "Monitoring, pause/resume/stop and queue dispatch of Prusa printers through a Prusa Connect Local server";

    /// <inheritdoc />
    public Type ClientType => typeof(PrusaConnectLocalClient);

    /// <inheritdoc />
    public Type ClientInterfaceType => typeof(IPrusaConnectLocalClient);

    /// <inheritdoc />
    public Type? StatusClientType => typeof(PrusaConnectLocalStatusClient);

    /// <inheritdoc />
    public Type? StatusClientInterfaceType => typeof(IPrinterStatusClient);

    /// <inheritdoc />
    public BackendTelemetryCadence TelemetryCadence =>
        new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60));

    /// <inheritdoc />
    public Version Version => new(1, 0, 0);

    /// <inheritdoc />
    public void RegisterServices(IServiceCollection services)
    {
        // Services registered via RegisterAdditionalServices
    }

    /// <inheritdoc />
    public void RegisterAdditionalServices(IServiceCollection services)
    {
        services.AddSingleton<PrusaConnectLocalTemperatureHistory>();

        // The client must use the vetted egress client so every request passes the SSRF policy.
        services.AddScoped<IPrusaConnectLocalClient>(provider =>
        {
            ILogger<PrusaConnectLocalClient> logger = provider.GetRequiredService<ILoggerFactory>()
                .CreateLogger<PrusaConnectLocalClient>();
            HttpClient httpClient = CreateVettedHttpClient(provider);
            BackendTimeoutSettings timeouts = provider.GetRequiredService<IOptions<BackendTimeoutSettings>>().Value;
#pragma warning disable IDISP005 // Ownership transfers to the scoped client, which disposes it.
            return new PrusaConnectLocalClient(httpClient, logger, ownsHttpClient: true, timeouts)
            {
                TemperatureHistory = provider.GetRequiredService<PrusaConnectLocalTemperatureHistory>(),
            };
#pragma warning restore IDISP005
        });

        services.AddSingleton<IHostedService, PrusaConnectLocalTelemetryService>();

        // Server-level discovery and automatic enrolment (issue #4242).
        services.AddScoped<Farm.Infrastructure.Services.PrusaConnectLocal.IPrusaConnectLocalDeviceDirectory, PrusaConnectLocalDeviceDirectory>();
        services.AddSingleton<IHostedService, PrusaConnectLocalServerDiscoveryService>();
    }

    /// <inheritdoc />
    public IEnumerable<string> GetConfigurationSections()
    {
        return [ConfigurationSection];
    }

    /// <summary>
    /// Creates an HTTP client from the vetted egress pipeline with the backend timeout ceiling.
    /// </summary>
    /// <param name="provider">The service provider.</param>
    /// <returns>A new HTTP client owned by the caller.</returns>
    internal static HttpClient CreateVettedHttpClient(IServiceProvider provider)
    {
        HttpClient httpClient = provider.GetRequiredService<IHttpClientFactory>().CreateClient("VettedEgress");
        BackendTimeoutSettings timeouts = provider.GetRequiredService<IOptions<BackendTimeoutSettings>>().Value;
        httpClient.Timeout = timeouts.HttpClientTimeoutCeiling;
        return httpClient;
    }
}
