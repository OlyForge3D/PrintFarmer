// <copyright file="PrusaLinkStatusClientLifetimeTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Text;
using Farm.Backend.Plugin.Core;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Infrastructure;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

public sealed class PrusaLinkStatusClientLifetimeTests
{
    [Fact]
    public async Task StatusClientFactory_PrusaLink_StatusSurvivesActivationScopeDisposal()
    {
        using var handler = new StatusHandler();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOptions<BackendTimeoutSettings>();
        services.AddSingleton<IHttpClientFactory>(new PerCallHttpClientFactory(handler));
        services.AddSingleton<ICircuitBreakerService, CircuitBreakerService>();
        services.AddSingleton(Mock.Of<ISpoolmanStatusCache>());
        services.AddScoped<ManagedSpoolProviderHelper>();
        new PrusaLinkBackendPlugin().RegisterAdditionalServices(services);
        await using ServiceProvider provider = services.BuildServiceProvider();

        var registry = new Mock<IBackendPluginRegistry>();
        registry.Setup(r => r.GetAllExtendedPlugins())
            .Returns([new PrusaLinkBackendPlugin()]);
        var factory = new PrinterStatusClientFactory(
            provider,
            registry.Object,
            NullLogger<PrinterStatusClientFactory>.Instance);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "MK4",
            ServerUrl = "http://prusalink.local",
            Backend = (int)PrinterBackend.PrusaLink,
        };

        IPrinterStatusClient statusClient = factory.GetStatusClient(PrinterBackend.PrusaLink);
        PrinterStatusDto first = await statusClient.GetPrinterStatusAsync(printer, CancellationToken.None);
        PrinterStatusDto second = await factory.GetStatusClient(PrinterBackend.PrusaLink)
            .GetPrinterStatusAsync(printer, CancellationToken.None);

        first.IsOnline.Should().BeTrue("the factory's disposed activation scope must not dispose the HttpClient used for status");
        first.State.Should().Be("IDLE");
        second.IsOnline.Should().BeTrue();
        handler.StatusRequests.Should().Be(2);
    }

    private sealed class StatusHandler : HttpMessageHandler
    {
        public int StatusRequests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/job", StringComparison.Ordinal))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
            }

            StatusRequests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"printer":{"state":"IDLE","temp_nozzle":21.0,"temp_bed":20.0}}""",
                    Encoding.UTF8,
                    "application/json"),
            });
        }
    }

    private sealed class PerCallHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
