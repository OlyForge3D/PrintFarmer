using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Farm.Backend.Plugin.FlashForge;
using Farm.Backend.Plugin.Moonraker;
using Farm.Backend.Plugin.OctoPrint;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Backend.Plugin.Sdcp;
using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

public class PrinterBackendCapabilitiesServiceTests
{
    [Fact]
    public async Task GetControlCapabilitiesAsync_NativeControls_DoesNotQueryVerifiedSafety()
    {
        var printer = new Printer { Id = Guid.NewGuid(), Backend = (int)PrinterBackend.Moonraker };
        var client = new Mock<IBackendClient>();
        client.As<ISupportsMovement>();
        client.As<ISupportsFilamentControl>();
        client.As<ISupportsFanControl>();
        client.As<ISupportsZOffsetAdjustment>();
        var discovery = client.As<ISupportsVerifiedSafetyDiscovery>();
        discovery.Setup(value => value.DiscoverVerifiedSafetyAsync(
                It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Discovery must not be a manual-command prerequisite."));
        client.As<ISupportsPrinterControlCapabilities>().SetupGet(value => value.ControlCapabilities)
            .Returns(new PrinterControlCapabilities { SupportsAbsoluteMovement = true });
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(value => value.GetClient(PrinterBackend.Moonraker)).Returns(client.Object);
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(value => value.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var service = new PrinterBackendCapabilitiesService(repo.Object, Mock.Of<IBackendCapabilityFactory>(), clients.Object);

        PrinterBackendCapabilitiesDto result = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetControlCapabilitiesAsync(printer.Id, default));

        Assert.True(result.SupportsRelativeMovement);
        Assert.True(result.SupportsAbsoluteMovement);
        Assert.True(result.SupportsFanControl);
        Assert.True(result.SupportsZOffsetAdjustment);
        Assert.True(result.SupportsFilamentLoad);
        Assert.True(result.SupportsFilamentUnload);
        Assert.True(result.SupportsFilamentChange);
        Assert.False(result.SupportsFanSpeedReadback);
        Assert.False(result.SupportsZOffsetReadback);
        discovery.Verify(value => value.DiscoverVerifiedSafetyAsync(
            It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(PrinterBackend.Moonraker, true, true, true, true, true, true)]
    [InlineData(PrinterBackend.OctoPrint, true, true, true, false, true, false)]
    [InlineData(PrinterBackend.PrusaLink, false, false, true, false, true, false)]
    [InlineData(PrinterBackend.FlashForge, false, false, true, false, true, false)]
    [InlineData(PrinterBackend.SDCP, false, false, false, false, true, false)]
    [InlineData(PrinterBackend.Unknown, false, false, false, false, false, false)]
    [InlineData((PrinterBackend)999, false, false, false, false, false, false)]
    public async Task GetByPrinterIdAsync_ConcreteBackend_ReportsPluginDeclaredControls(
        PrinterBackend backend,
        bool homing,
        bool homingZ,
        bool heaters,
        bool gcode,
        bool sensorTelemetry,
        bool sensorControl)
    {
        using var handler = new PrusaMovementProbeHandler(HttpStatusCode.NotFound);
        using var http = new HttpClient(handler);
        IBackendClient client = backend switch
        {
            PrinterBackend.Moonraker => new MoonrakerClient(
                http, NullLogger<MoonrakerClient>.Instance, new BackendTimeoutSettings()),
            PrinterBackend.OctoPrint => new OctoPrintClient(http),
            PrinterBackend.PrusaLink => new PrusaLinkClient(http),
            PrinterBackend.FlashForge => new FlashForgeClient(
                NullLogger<FlashForgeClient>.Instance, new BackendTimeoutSettings()),
            PrinterBackend.SDCP => new SdcpClient(
                http, NullLogger<SdcpClient>.Instance, new BackendTimeoutSettings()),
            _ => Mock.Of<IBackendClient>(),
        };
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(factory => factory.GetClient(It.IsAny<PrinterBackend>())).Returns(client);
        var capabilities = new BackendCapabilityFactory(
            clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "capability-test",
            Backend = (int)backend,
            ServerUrl = "http://printer.local",
            BackendPort = 8899,
            FrontendPort = 8080,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var service = new PrinterBackendCapabilitiesService(repo.Object, capabilities, clients.Object);

        PrinterBackendCapabilitiesDto dto = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None));

        Assert.Equal(homing, dto.SupportsHoming);
        Assert.Equal(homing, dto.SupportsHomingXY);
        Assert.Equal(homingZ, dto.SupportsHomingZ);
        Assert.Equal(heaters, dto.SupportsHotendTemperature);
        Assert.Equal(heaters, dto.SupportsBedTemperature);
        Assert.Equal(gcode, dto.SupportsExtrusion);
        Assert.Equal(gcode, dto.SupportsDisableMotors);
        bool emergencyStop = backend is PrinterBackend.Moonraker or PrinterBackend.OctoPrint;
        Assert.Equal(emergencyStop, dto.SupportsEmergencyStop);
        Assert.Equal(homing ? new[] { "x", "y", "z" } : [], dto.SupportedAxes);
        Assert.True(dto.SupportsZOffset);
        Assert.Equal(homing, dto.SupportsRelativeMovement);
        Assert.Equal(backend == PrinterBackend.Moonraker, dto.SupportsAbsoluteMovement);
        Assert.False(dto.SupportsZOffsetFirmwareSave);
        Assert.Equal(backend == PrinterBackend.Moonraker, dto.SupportsFilamentLoad);
        Assert.Equal(backend == PrinterBackend.Moonraker, dto.SupportsFilamentUnload);
        Assert.Equal(backend == PrinterBackend.Moonraker, dto.SupportsFilamentChange);
        Assert.Equal(sensorTelemetry, dto.SupportsSensorTelemetry);
        Assert.Equal(sensorControl, dto.SupportsSensorControl);
        Assert.Equal(backend == PrinterBackend.Moonraker, dto.SupportsSpeedFactorControl);
        Assert.Equal(backend == PrinterBackend.Moonraker, dto.SupportsFlowFactorControl);
        Assert.Equal(
            homing
                ? PrinterMovementSupportStatus.Supported
                : PrinterMovementSupportStatus.Unsupported,
            dto.MovementSupportStatus);
        JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web);
        jsonOptions.Converters.Add(new JsonStringEnumConverter());
        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(dto, jsonOptions));
        Assert.Equal(dto.MovementSupportStatus.ToString(),
            json.RootElement.GetProperty("movementSupportStatus").GetString());
        Assert.Equal(backend == PrinterBackend.Moonraker, json.RootElement.GetProperty("supportsSpeedFactorControl").GetBoolean());
        Assert.Equal(backend == PrinterBackend.Moonraker, json.RootElement.GetProperty("supportsFlowFactorControl").GetBoolean());
        Assert.Equal(backend == PrinterBackend.Moonraker ? 0.01 : null, dto.RuntimeFactorStepPercent);
        Assert.Equal(backend == PrinterBackend.Moonraker, json.RootElement.TryGetProperty("runtimeFactorStepPercent", out _));
        Assert.Equal(backend == PrinterBackend.Moonraker ? 1 : null, dto.RuntimeFactorMinimumPercent);
        Assert.Equal(backend == PrinterBackend.Moonraker, json.RootElement.TryGetProperty("runtimeFactorMinimumPercent", out _));
        Assert.Equal(emergencyStop, json.RootElement.GetProperty("supportsEmergencyStop").GetBoolean());
        Assert.Equal(
            VerifiedSafetyDiscoveryState.Unavailable,
            dto.VerifiedSafety.Discovery.State);
        Assert.Equal(
            VerifiedSafetySupport.Unknown,
            dto.VerifiedSafety.Operations.AbsoluteMovement.Support);

        if (backend == PrinterBackend.Moonraker)
        {
            Assert.True(dto.SupportsMovement);
            Assert.True(dto.SupportsFilamentControl);
            Assert.True(dto.SupportsControlOperations);
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, false)]
    [InlineData(HttpStatusCode.MethodNotAllowed, true)]
    public async Task GetControlCapabilitiesAsync_PrusaVariant_UsesReadOnlyEndpointEvidence(
        HttpStatusCode status, bool supported)
    {
        using var handler = new PrusaMovementProbeHandler(status);
        using var http = new HttpClient(handler);
        var client = new PrusaLinkClient(http);
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(factory => factory.GetClient(PrinterBackend.PrusaLink)).Returns(client);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "col1",
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://printer.local",
            BackendPort = 80,
        };
        var repository = new Mock<IPrintersRepository>();
        repository.Setup(repo => repo.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var service = new PrinterBackendCapabilitiesService(repository.Object, factory, clients.Object);

        PrinterBackendCapabilitiesDto result = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetControlCapabilitiesAsync(printer.Id, default));

        Assert.Equal(supported, result.SupportsMovement);
        Assert.Equal(supported, result.SupportsRelativeMovement);
        Assert.Equal(supported, result.SupportsHoming);
        Assert.Equal(supported, result.SupportsHomingXY);
        Assert.Equal(supported, result.SupportsHomingZ);
        Assert.Equal(
            supported ? PrinterMovementSupportStatus.Supported : PrinterMovementSupportStatus.Unsupported,
            result.MovementSupportStatus);
        Assert.False(result.SupportsAbsoluteMovement);
        Assert.Equal(supported ? new[] { "x", "y", "z" } : [], result.SupportedAxes);
        Assert.True(result.SupportsHotendTemperature);
        Assert.Equal(HttpMethod.Get, Assert.Single(handler.Methods));
        Assert.Equal("/api/printer/printhead", Assert.Single(handler.Uris).AbsolutePath);
    }

    [Fact]
    public async Task GetControlCapabilitiesAsync_MovementEvidence_IsSharedAcrossScopesAndKeyedByPrinterIdentity()
    {
        using var handler = new PrusaMovementProbeHandler(HttpStatusCode.MethodNotAllowed);
        using var http = new HttpClient(handler);
        var client = new PrusaLinkClient(http);
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(factory => factory.GetClient(PrinterBackend.PrusaLink)).Returns(client);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://printer.local",
            Credential = new PrinterCredential { ApiKey = "fixture-key" },
        };
        var repository = new Mock<IPrintersRepository>();
        repository.Setup(repo => repo.FindByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        async Task ReadCapabilitiesAsync() =>
            Assert.True((await new PrinterBackendCapabilitiesService(
                repository.Object, factory, clients.Object, movementCache: cache)
                .GetControlCapabilitiesAsync(printer.Id, default))!.SupportsHoming);

        await ReadCapabilitiesAsync();
        await ReadCapabilitiesAsync();
        Assert.Single(handler.Methods);

        printer.ServerUrl = "http://other-printer.local";
        await ReadCapabilitiesAsync();
        printer.Revision++;
        await ReadCapabilitiesAsync();
        printer.ConfigurationRevision++;
        await ReadCapabilitiesAsync();
        printer.Credential = new PrinterCredential { ApiKey = "replacement-fixture-key" };
        await ReadCapabilitiesAsync();
        printer.Id = Guid.NewGuid();
        await ReadCapabilitiesAsync();
        Assert.Equal(6, handler.Methods.Count);
        Assert.All(handler.Methods, method => Assert.Equal(HttpMethod.Get, method));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task GetControlCapabilitiesAsync_InconclusiveMovementEvidence_IsNotCached(
        HttpStatusCode status,
        bool transportFailure)
    {
        using var handler = new PrusaMovementProbeHandler(status) { FailNext = transportFailure };
        using var http = new HttpClient(handler);
        var client = new PrusaLinkClient(http);
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(factory => factory.GetClient(PrinterBackend.PrusaLink)).Returns(client);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://printer.local",
        };
        var repository = new Mock<IPrintersRepository>();
        repository.Setup(repo => repo.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var service = new PrinterBackendCapabilitiesService(repository.Object, factory, clients.Object, movementCache: cache);

        PrinterBackendCapabilitiesDto inconclusive =
            (await service.GetControlCapabilitiesAsync(printer.Id, default))!;
        Assert.Equal(PrinterMovementSupportStatus.Unknown, inconclusive.MovementSupportStatus);
        Assert.False(inconclusive.SupportsMovement);
        Assert.False(inconclusive.SupportsRelativeMovement);
        Assert.False(inconclusive.SupportsHoming);
        handler.Status = HttpStatusCode.MethodNotAllowed;
        PrinterBackendCapabilitiesDto supported =
            (await service.GetControlCapabilitiesAsync(printer.Id, default))!;
        Assert.Equal(PrinterMovementSupportStatus.Supported, supported.MovementSupportStatus);
        Assert.True(supported.SupportsHoming);
        Assert.True((await service.GetControlCapabilitiesAsync(printer.Id, default))!.SupportsHoming);
        Assert.Equal(2, handler.Methods.Count);
    }

    [Fact]
    public async Task GetControlCapabilitiesAsync_DiscoveredControls_ReplaceStaticDeclarations_AndOnlyConclusiveResultsAreCached()
    {
        var backendClient = new Mock<IBackendClient>();
        Mock<ISupportsControlCapabilityDiscovery> discovery = backendClient.As<ISupportsControlCapabilityDiscovery>();
        backendClient.As<ISupportsMovement>();
        backendClient.As<ISupportsTemperatureControl>();
        Mock<ISupportsRuntimeFactorControl> runtimeFactors = backendClient.As<ISupportsRuntimeFactorControl>();
        runtimeFactors.SetupGet(c => c.RuntimeFactorStepPercent).Returns(1);
        runtimeFactors.SetupGet(c => c.RuntimeFactorMinimumPercent).Returns(20);
        backendClient.As<ISupportsPrinterControlCapabilities>()
            .SetupGet(c => c.ControlCapabilities)
            .Returns(new PrinterControlCapabilities { SupportsHoming = true, SupportsBedTemperature = true, SupportedAxes = ["x", "y", "z"] });
        discovery.SetupSequence(d => d.DiscoverControlCapabilitiesAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrinterControlCapabilities?)null)
            .ReturnsAsync(new PrinterControlCapabilities { SupportsHotendTemperature = true, SupportsFlowFactor = true })
            .ThrowsAsync(new InvalidOperationException("Conclusive discovery must be cached."));
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(factory => factory.GetClient(PrinterBackend.PrusaConnectLocal)).Returns(backendClient.Object);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)PrinterBackend.PrusaConnectLocal,
            ServerUrl = "http://192.0.2.10/api/v1/devices/11111111-2222-4333-8444-555555555555",
        };
        var repository = new Mock<IPrintersRepository>();
        repository.Setup(repo => repo.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var service = new PrinterBackendCapabilitiesService(repository.Object, factory, clients.Object, movementCache: cache);

        PrinterBackendCapabilitiesDto inconclusive = (await service.GetControlCapabilitiesAsync(printer.Id, default))!;
        PrinterBackendCapabilitiesDto discovered = (await service.GetControlCapabilitiesAsync(printer.Id, default))!;
        PrinterBackendCapabilitiesDto cached = (await service.GetControlCapabilitiesAsync(printer.Id, default))!;

        Assert.Equal(PrinterMovementSupportStatus.Unknown, inconclusive.MovementSupportStatus);
        Assert.False(inconclusive.SupportsHoming);
        Assert.False(inconclusive.SupportsTemperatureControl);
        Assert.False(inconclusive.SupportsBedTemperature);
        Assert.False(inconclusive.SupportsFlowFactorControl);
        foreach (PrinterBackendCapabilitiesDto dto in new[] { discovered, cached })
        {
            Assert.Equal(PrinterMovementSupportStatus.Unsupported, dto.MovementSupportStatus);
            Assert.False(dto.SupportsMovement);
            Assert.False(dto.SupportsHoming);
            Assert.Empty(dto.SupportedAxes);
            Assert.True(dto.SupportsTemperatureControl);
            Assert.True(dto.SupportsHotendTemperature);
            Assert.False(dto.SupportsBedTemperature);
            Assert.False(dto.SupportsSpeedFactorControl);
            Assert.True(dto.SupportsFlowFactorControl);
            Assert.Equal(1, dto.RuntimeFactorStepPercent);
            Assert.Equal(20, dto.RuntimeFactorMinimumPercent);
        }
        Assert.Null(inconclusive.RuntimeFactorStepPercent);
        Assert.Null(inconclusive.RuntimeFactorMinimumPercent);
    }

    [Fact]
    public async Task GetByPrinterIdAsync_FanAndZOffsetWrites_DoNotRequireReadbacks()
    {
        Guid printerId = Guid.NewGuid();
        var backendClient = new Mock<IBackendClient>();
        backendClient.As<ISupportsFanControl>();
        backendClient.As<ISupportsZOffsetAdjustment>();
        var backendClients = new Mock<IBackendClientFactory>();
        backendClients.Setup(factory => factory.GetClient(PrinterBackend.Moonraker))
            .Returns(backendClient.Object);
        var capabilityFactory = new Mock<IBackendCapabilityFactory>();
        capabilityFactory.Setup(factory => factory.GetSupportedCapabilities(PrinterBackend.Moonraker))
            .Returns(BackendCapabilities.None);
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Backend = (int)PrinterBackend.Moonraker,
            });
        var statusCache = new Mock<IPrinterStatusCacheReader>();
        var service = new PrinterBackendCapabilitiesService(
            repo.Object,
            capabilityFactory.Object,
            backendClients.Object,
            statusCacheReader: statusCache.Object);

        PrinterBackendCapabilitiesDto unknown = (await service.GetByPrinterIdAsync(
            printerId,
            CancellationToken.None))!;
        Assert.True(unknown.SupportsFanControl);
        Assert.False(unknown.SupportsFanSpeedReadback);
        Assert.True(unknown.SupportsZOffsetAdjustment);
        Assert.False(unknown.SupportsZOffsetReadback);

        PrinterStatusDto liveStatus = new(
            printerId,
            IsOnline: true,
            State: "idle",
            FanSpeedPercent: 70,
            LiveZOffsetMm: 0.025);
        statusCache.Setup(cache => cache.GetSnapshot(printerId))
            .Returns(new PrinterStatusCacheSnapshot(liveStatus, DateTime.UtcNow));

        PrinterBackendCapabilitiesDto known = (await service.GetByPrinterIdAsync(
            printerId,
            CancellationToken.None))!;
        Assert.True(known.SupportsFanControl);
        Assert.True(known.SupportsFanSpeedReadback);
        Assert.True(known.SupportsZOffsetAdjustment);
        Assert.True(known.SupportsZOffsetReadback);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task GetByPrinterIdAsync_SensorFlagsFollowOptInInterfaces(bool telemetry, bool control)
    {
        Guid printerId = Guid.NewGuid();
        var backendClient = new Mock<IBackendClient>();
        if (control)
        {
            backendClient.As<ISupportsSensorControl>();
        }
        else if (telemetry)
        {
            backendClient.As<ISupportsSensorTelemetry>();
        }

        var backendClients = new Mock<IBackendClientFactory>();
        backendClients.Setup(factory => factory.GetClient(PrinterBackend.Moonraker))
            .Returns(backendClient.Object);
        var capabilityFactory = new Mock<IBackendCapabilityFactory>();
        capabilityFactory.Setup(factory => factory.GetSupportedCapabilities(PrinterBackend.Moonraker))
            .Returns(BackendCapabilities.None);
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer { Id = printerId, Backend = (int)PrinterBackend.Moonraker });
        var service = new PrinterBackendCapabilitiesService(
            repo.Object,
            capabilityFactory.Object,
            backendClients.Object);

        PrinterBackendCapabilitiesDto dto = (await service.GetByPrinterIdAsync(printerId, CancellationToken.None))!;

        Assert.Equal(telemetry, dto.SupportsSensorTelemetry);
        Assert.Equal(control, dto.SupportsSensorControl);
        Assert.False(dto.SupportsFanControl);
    }

    [Fact]
    public async Task GetByPrinterIdAsync_CustomBackendMetadata_ProjectsOnlyDeclaredImplementedControls()
    {
        var backend = (PrinterBackend)999;
        var client = new Mock<IBackendClient>();
        client.As<ISupportsMovement>();
        client.As<ISupportsTemperatureControl>();
        client.As<ISupportsMotorControl>();
        client.As<ISupportsPrinterControlCapabilities>()
            .SetupGet(value => value.ControlCapabilities)
            .Returns(new PrinterControlCapabilities
            {
                SupportsHomingZ = true,
                SupportsBedTemperature = true,
                SupportsDisableMotors = true,
                SupportsExtrusion = true,
                SupportedAxes = ["z"],
            });
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(value => value.GetClient(backend)).Returns(client.Object);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)backend,
            ServerUrl = "http://printer.local",
            BackendPort = 9000,
            FrontendPort = 8000,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(value => value.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var service = new PrinterBackendCapabilitiesService(repo.Object, factory, clients.Object);

        PrinterBackendCapabilitiesDto result = (await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None))!;

        Assert.False(result.SupportsHoming);
        Assert.False(result.SupportsHomingXY);
        Assert.True(result.SupportsHomingZ);
        Assert.False(result.SupportsHotendTemperature);
        Assert.True(result.SupportsBedTemperature);
        Assert.True(result.SupportsDisableMotors);
        Assert.False(result.SupportsExtrusion);
        Assert.Equal(["z"], result.SupportedAxes);
        Assert.False(result.SupportsAbsoluteMovement);
        Assert.False(result.SupportsZOffsetFirmwareSave);
    }

    [Fact]
    public async Task GetByPrinterIdAsync_TypedInterfacesWithoutMetadata_RemainsConservative()
    {
        var client = new Mock<IBackendClient>();
        client.As<ISupportsMovement>();
        client.As<ISupportsTemperatureControl>();
        client.As<ISupportsMotorControl>();
        client.As<ISupportsExtrusionControl>();
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(value => value.GetClient(It.IsAny<PrinterBackend>())).Returns(client.Object);
        var printer = new Printer { Id = Guid.NewGuid(), Backend = (int)PrinterBackend.Moonraker };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(value => value.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var factory = new BackendCapabilityFactory(clients.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var service = new PrinterBackendCapabilitiesService(repo.Object, factory, clients.Object);

        PrinterBackendCapabilitiesDto result = (await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None))!;

        Assert.False(result.SupportsHoming);
        Assert.False(result.SupportsHomingXY);
        Assert.False(result.SupportsHomingZ);
        Assert.False(result.SupportsHotendTemperature);
        Assert.False(result.SupportsBedTemperature);
        Assert.False(result.SupportsDisableMotors);
        Assert.False(result.SupportsExtrusion);
        Assert.Empty(result.SupportedAxes);
    }

    [Theory]
    [InlineData(PrinterBackend.PrusaLink)]
    [InlineData(PrinterBackend.FlashForge)]
    public async Task GetByPrinterIdAsync_TemperatureInterfaceWithoutMetadata_DoesNotAdvertiseTemperature(
        PrinterBackend backend)
    {
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)backend,
            ServerUrl = "http://printer.local",
            BackendPort = 8899,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var factory = new Mock<IBackendCapabilityFactory>();
        ISupportsTemperatureControl? temperatureClient = Mock.Of<ISupportsTemperatureControl>();
        factory.Setup(capabilities => capabilities.TryGetTemperatureControlClientTyped(backend, out temperatureClient))
            .Returns(true);
        var service = new PrinterBackendCapabilitiesService(repo.Object, factory.Object);

        PrinterBackendCapabilitiesDto dto = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None));

        Assert.False(dto.SupportsHotendTemperature);
        Assert.False(dto.SupportsBedTemperature);
    }

    [Fact]
    public async Task GetByPrinterIdAsync_BroadFlagsWithoutTypedClients_DoesNotEnablePhysicalOperations()
    {
        var printer = new Printer { Id = Guid.NewGuid(), Backend = (int)PrinterBackend.Moonraker };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var factory = new Mock<IBackendCapabilityFactory>();
        factory.Setup(capabilities => capabilities.GetSupportedCapabilities(PrinterBackend.Moonraker))
            .Returns(BackendCapabilities.All);
        var service = new PrinterBackendCapabilitiesService(repo.Object, factory.Object);

        PrinterBackendCapabilitiesDto dto = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None));

        Assert.True(dto.SupportsMovement);
        Assert.True(dto.SupportsTemperatureControl);
        Assert.True(dto.SupportsFilamentControl);
        Assert.False(dto.SupportsHoming);
        Assert.False(dto.SupportsHotendTemperature);
        Assert.False(dto.SupportsBedTemperature);
        Assert.False(dto.SupportsExtrusion);
        Assert.False(dto.SupportsDisableMotors);
        Assert.False(dto.SupportsEmergencyStop);
        Assert.Empty(dto.SupportedAxes);
    }

    [Fact]
    public async Task GetByIdsAsync_LoadsOnlyRequestedPrintersWithoutFullFleetRead()
    {
        var printer = new Printer { Id = Guid.NewGuid(), Name = "allowed", Backend = (int)PrinterBackend.Moonraker };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.GetByIdsAsync(
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.SequenceEqual(new[] { printer.Id })),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([printer]);
        var service = new PrinterBackendCapabilitiesService(repo.Object, Mock.Of<IBackendCapabilityFactory>());

        PrinterBackendCapabilitiesDto[] result =
            (await service.GetByIdsAsync([printer.Id], CancellationToken.None)).ToArray();

        Assert.Equal(printer.Id, Assert.Single(result).PrinterId);
        repo.Verify(repository => repository.GetAllAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetByIdsAsync_Empty_DoesNotQueryRepository()
    {
        var repo = new Mock<IPrintersRepository>(MockBehavior.Strict);
        var service = new PrinterBackendCapabilitiesService(repo.Object, Mock.Of<IBackendCapabilityFactory>());

        Assert.Empty(await service.GetByIdsAsync([], CancellationToken.None));
        repo.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetByPrinterIdAsync_MissingPrinter_ReturnsNullWithoutResolvingBackend()
    {
        var factory = new Mock<IBackendCapabilityFactory>(MockBehavior.Strict);
        var service = new PrinterBackendCapabilitiesService(Mock.Of<IPrintersRepository>(), factory.Object);

        Assert.Null(await service.GetByPrinterIdAsync(Guid.NewGuid(), CancellationToken.None));
        factory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetByPrinterIdAsync_AuthoritativeDiscovery_ProjectsSupportedOperations()
    {
        Guid printerId = Guid.NewGuid();
        DateTime observedAtUtc = DateTime.UtcNow;
        var supported = new VerifiedSafetyOperationCapabilityDto(
            VerifiedSafetySupport.Supported,
            "test.discovery",
            observedAtUtc);
        PrinterVerifiedSafetyDto discovered = PrinterVerifiedSafetyDto.Unknown(
            discoveryState: VerifiedSafetyDiscoveryState.Partial) with
        {
            Operations = PrinterVerifiedSafetyDto.Unknown().Operations with
            {
                AbsoluteMovement = supported,
                FilamentLoad = supported,
                FilamentUnload = supported,
            },
        };
        var printer = new Printer
        {
            Id = printerId,
            Name = "discovered",
            Backend = (int)PrinterBackend.Moonraker,
            ServerUrl = "http://printer.local",
            BackendPort = 7125,
            FrontendPort = 8080,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(
                printerId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var client = new Mock<IBackendClient>();
        client.As<ISupportsVerifiedSafetyDiscovery>()
            .Setup(value => value.DiscoverVerifiedSafetyAsync(
                "http://printer.local:7125",
                It.IsAny<PrinterCredential?>(),
                "1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(discovered);
        var backendFactory = new Mock<IBackendClientFactory>();
        backendFactory.Setup(value => value.GetClient(PrinterBackend.Moonraker))
            .Returns(client.Object);
        var service = new PrinterBackendCapabilitiesService(
            repo.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            backendFactory.Object);

        PrinterBackendCapabilitiesDto result =
            Assert.IsType<PrinterBackendCapabilitiesDto>(
                await service.GetByPrinterIdAsync(
                    printerId,
                    CancellationToken.None));

        Assert.False(result.SupportsAbsoluteMovement); // safety evidence is not a transport implementation
        Assert.False(result.SupportsRelativeMovement); // no movement client
        Assert.False(result.SupportsFilamentLoad);
        Assert.False(result.SupportsFilamentUnload);
        Assert.False(result.SupportsFilamentChange);
        Assert.Equal(
            VerifiedSafetyFactState.Unknown,
            result.VerifiedSafety.Extrusion.MinimumSafeMeasuredHotendTemperatureC.State);
        Assert.Same(discovered, result.VerifiedSafety);
    }

    [Theory]
    [InlineData(PrinterBackend.Moonraker, VerifiedSafetySupport.Supported, true)]
    [InlineData(PrinterBackend.Moonraker, VerifiedSafetySupport.Unknown, true)]
    [InlineData(PrinterBackend.Moonraker, VerifiedSafetySupport.Unsupported, true)]
    [InlineData(PrinterBackend.OctoPrint, VerifiedSafetySupport.Supported, false)]
    [InlineData(PrinterBackend.PrusaLink, VerifiedSafetySupport.Supported, false)]
    public async Task GetByPrinterIdAsync_ManualMovement_FollowsNativeTransportNotSafetyEvidence(
        PrinterBackend backend,
        VerifiedSafetySupport absoluteSupport,
        bool expectedAbsolute)
    {
        PrinterVerifiedSafetyDto discovered = PrinterVerifiedSafetyDto.Unknown(
            discoveryState: VerifiedSafetyDiscoveryState.Verified) with
        {
            Operations = PrinterVerifiedSafetyDto.Unknown().Operations with
            {
                AbsoluteMovement = new VerifiedSafetyOperationCapabilityDto(
                    absoluteSupport, "test.discovery", DateTime.UtcNow),
            },
        };
        var client = new Mock<IBackendClient>();
        client.As<ISupportsMovement>();
        client.As<ISupportsPrinterControlCapabilities>()
            .SetupGet(value => value.ControlCapabilities)
            .Returns(new PrinterControlCapabilities
            {
                SupportsAbsoluteMovement = expectedAbsolute,
                SupportsHoming = true,
                SupportsHomingXY = true,
                SupportsHomingZ = true,
                SupportedAxes = ["x", "y", "z"],
            });
        client.As<ISupportsVerifiedSafetyDiscovery>()
            .Setup(value => value.DiscoverVerifiedSafetyAsync(
                It.IsAny<string>(),
                It.IsAny<PrinterCredential?>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(discovered);
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(value => value.GetClient(backend)).Returns(client.Object);
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)backend,
            ServerUrl = "http://printer.local",
            BackendPort = 7125,
            FrontendPort = 80,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(value => value.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var service = new PrinterBackendCapabilitiesService(
            repo.Object, Mock.Of<IBackendCapabilityFactory>(), clients.Object);

        PrinterBackendCapabilitiesDto result = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None));

        Assert.True(result.SupportsRelativeMovement);
        Assert.Equal(expectedAbsolute, result.SupportsAbsoluteMovement);
        Assert.Equal(["x", "y", "z"], result.SupportedAxes);
    }

    [Fact]
    public async Task InvalidateVerifiedSafety_AcrossServiceScopes_EvictsSharedDiscovery()
    {
        Guid printerId = Guid.NewGuid();
        var supported = new VerifiedSafetyOperationCapabilityDto(
            VerifiedSafetySupport.Supported,
            "test",
            DateTime.UtcNow);
        PrinterVerifiedSafetyDto first = PrinterVerifiedSafetyDto.Unknown() with
        {
            Operations = PrinterVerifiedSafetyDto.Unknown().Operations with
            {
                FilamentLoad = supported,
            },
        };
        PrinterVerifiedSafetyDto second = PrinterVerifiedSafetyDto.Unknown();
        var printer = new Printer
        {
            Id = printerId,
            Backend = (int)PrinterBackend.Moonraker,
            ServerUrl = "http://printer.local",
            BackendPort = 7125,
            FrontendPort = 8080,
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(
                printerId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var client = new Mock<IBackendClient>();
        client.As<ISupportsVerifiedSafetyDiscovery>()
            .SetupSequence(value => value.DiscoverVerifiedSafetyAsync(
                "http://printer.local:7125",
                It.IsAny<PrinterCredential?>(),
                "1",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(first)
            .ReturnsAsync(second);
        var backendFactory = new Mock<IBackendClientFactory>();
        backendFactory.Setup(value => value.GetClient(PrinterBackend.Moonraker))
            .Returns(client.Object);
        using var memoryCache = new MemoryCache(new MemoryCacheOptions());
        var sharedCache = new PrinterVerifiedSafetyCache(memoryCache);
        var firstScope = new PrinterBackendCapabilitiesService(
            repo.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            backendFactory.Object,
            sharedCache);
        var secondScope = new PrinterBackendCapabilitiesService(
            repo.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            backendFactory.Object,
            sharedCache);

        PrinterBackendCapabilitiesDto firstResult =
            (await firstScope.GetByPrinterIdAsync(
                printerId,
                CancellationToken.None))!;
        PrinterBackendCapabilitiesDto cachedAcrossScope =
            (await secondScope.GetByPrinterIdAsync(
                printerId,
                CancellationToken.None))!;
        secondScope.InvalidateVerifiedSafety(printerId);
        PrinterBackendCapabilitiesDto refreshed =
            (await firstScope.GetByPrinterIdAsync(
                printerId,
                CancellationToken.None))!;

        Assert.Equal(VerifiedSafetySupport.Supported, firstResult.VerifiedSafety.Operations.FilamentLoad.Support);
        Assert.Equal(VerifiedSafetySupport.Supported, cachedAcrossScope.VerifiedSafety.Operations.FilamentLoad.Support);
        Assert.Equal(VerifiedSafetySupport.Unknown, refreshed.VerifiedSafety.Operations.FilamentLoad.Support);
        client.As<ISupportsVerifiedSafetyDiscovery>().Verify(value =>
            value.DiscoverVerifiedSafetyAsync(
                "http://printer.local:7125",
                It.IsAny<PrinterCredential?>(),
                "1",
                It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task GetByPrinterIdAsync_UnknownBackend_ReturnsUnknownSafety()
    {
        Guid printerId = Guid.NewGuid();
        var printer = new Printer
        {
            Id = printerId,
            Backend = 999,
            ServerUrl = "http://printer.local",
        };
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(
                printerId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var backendFactory = new Mock<IBackendClientFactory>();
        backendFactory.Setup(value => value.GetClient((PrinterBackend)999))
            .Throws(new ArgumentException("Unsupported backend."));
        var service = new PrinterBackendCapabilitiesService(
            repo.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            backendFactory.Object);

        PrinterBackendCapabilitiesDto result =
            (await service.GetByPrinterIdAsync(
                printerId,
                CancellationToken.None))!;

        Assert.Equal(
            VerifiedSafetyDiscoveryState.Unavailable,
            result.VerifiedSafety.Discovery.State);
        Assert.Equal(
            VerifiedSafetySupport.Unknown,
            result.VerifiedSafety.Operations.AbsoluteMovement.Support);
    }

    [Theory]
    [InlineData("http://printer.local", 7125, 80, "http://printer.local:7125", "http://printer.local")]
    [InlineData("http://printer.local", 4408, 80, "http://printer.local:4408", "http://printer.local")]
    [InlineData("http://printer.local", 80, 8080, "http://printer.local", "http://printer.local:8080")]
    [InlineData("https://printer.local", 443, 8443, "https://printer.local", "https://printer.local:8443")]
    [InlineData("https://printer.local:8443/moonraker", 9443, 8443, "https://printer.local:9443/moonraker", "https://printer.local:8443/moonraker")]
    [InlineData("http://[::1]", 7125, 80, "http://[::1]:7125", "http://[::1]")]
    public void BackendUrl_SplitPorts_UsesBackendAndPreservesFrontend(
        string serverUrl, int backendPort, int frontendPort, string expectedBackend, string expectedFrontend)
    {
        var printer = new Printer
        {
            Backend = (int)PrinterBackend.Moonraker,
            ServerUrl = serverUrl,
            BackendPort = backendPort,
            FrontendPort = frontendPort,
        };

        Assert.Equal(expectedBackend, printer.BackendUrl);
        Assert.Equal(expectedFrontend, printer.FrontendUrl);
    }

    [Theory]
    [InlineData(7125)]
    [InlineData(4408)]
    public async Task GetByPrinterIdAsync_FrontendReturnsHtml_DiscoversMovementFromBackend(int backendPort)
    {
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Backend = (int)PrinterBackend.Moonraker,
            ServerUrl = "http://printer.local",
            BackendPort = backendPort,
            FrontendPort = 80,
        };
        using var handler = new SplitPortMoonrakerHandler(backendPort);
        using var http = new HttpClient(handler);
        var client = new MoonrakerClient(http, NullLogger<MoonrakerClient>.Instance, new BackendTimeoutSettings());
        var clients = new Mock<IBackendClientFactory>();
        clients.Setup(factory => factory.GetClient(PrinterBackend.Moonraker)).Returns(client);
        var repo = new Mock<IPrintersRepository>();
        repo.Setup(repository => repository.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var service = new PrinterBackendCapabilitiesService(
            repo.Object, Mock.Of<IBackendCapabilityFactory>(), clients.Object);

        PrinterBackendCapabilitiesDto result = Assert.IsType<PrinterBackendCapabilitiesDto>(
            await service.GetByPrinterIdAsync(printer.Id, CancellationToken.None));

        Assert.True(result.SupportsAbsoluteMovement);
        // Issue #3494: verified Klipper geometry must enable relative jog for mobile Move controls.
        Assert.True(result.SupportsRelativeMovement);
        Assert.True(result.SupportsHoming);
        Assert.Equal(["x", "y", "z"], result.SupportedAxes);
        using (JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web))))
        {
            Assert.True(json.RootElement.GetProperty("supportsRelativeMovement").GetBoolean());
        }

        Assert.Equal(VerifiedSafetyFactState.Verified, result.VerifiedSafety.Positioning.TravelEnvelopeMm.State);
        Assert.Equal(new SafetyVector3Dto(225, 232, 230), result.VerifiedSafety.Positioning.TravelEnvelopeMm.Value!.Maximum);
        Assert.Equal(new SafetyVector3Dto(0, 0, 0), result.VerifiedSafety.Positioning.CoordinateOriginMm.Value);
        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, uri => Assert.Equal(backendPort, uri.Port));
        Assert.Equal("http://printer.local", printer.FrontendUrl);
    }

    private sealed class SplitPortMoonrakerHandler(int backendPort) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Uri uri = request.RequestUri!;
            Requests.Add(uri);
            if (uri.Port != backendPort)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html>Fluidd</html>", Encoding.UTF8, "text/html"),
                });
            }

            string json = uri.AbsolutePath switch
            {
                "/printer/objects/list" => """{"result":{"objects":["toolhead","gcode_move"]}}""",
                "/printer/objects/query" => """
                    {"result":{"status":{
                      "toolhead":{"axis_minimum":[-20,-20,-10,0],"axis_maximum":[225,232,230,0]},
                      "gcode_move":{"homing_origin":[0,0,0,0]}
                    }}}
                    """,
                _ => throw new InvalidOperationException($"Unexpected test endpoint: {uri.AbsolutePath}"),
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            });
        }
    }

    [Fact]
    public void MovementSupportStatus_DefaultMatchesMovementCapabilityEvidence()
    {
        var supported = new PrinterBackendCapabilitiesDto(
            Guid.NewGuid(), "supported", PrinterBackend.Moonraker, SupportsMovement: true);
        var unknown = new PrinterBackendCapabilitiesDto(
            Guid.NewGuid(), "unknown", PrinterBackend.Moonraker);

        Assert.Equal(PrinterMovementSupportStatus.Supported, supported.MovementSupportStatus);
        Assert.Equal(PrinterMovementSupportStatus.Unknown, unknown.MovementSupportStatus);
    }

    [Fact]
    public void Serialize_AdditiveCapabilities_PreservesLegacyNamesAndUsesCamelCase()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        var dto = new PrinterBackendCapabilitiesDto(
            Guid.NewGuid(), "wire-test", PrinterBackend.Moonraker,
            SupportsMovement: true, SupportsFilamentControl: true)
        {
            SupportsExtrusion = true,
            SupportsDisableMotors = true,
            SupportsZOffset = true,
            SupportsHoming = true,
            SupportsHomingXY = true,
            SupportsHomingZ = true,
            SupportsHotendTemperature = true,
            SupportsBedTemperature = true,
            SupportedAxes = ["x", "y", "z"],
        };

        using JsonDocument json = JsonDocument.Parse(JsonSerializer.Serialize(dto, options));
        Assert.Equal("Moonraker", json.RootElement.GetProperty("backend").GetString());
        Assert.True(json.RootElement.GetProperty("supportsMovement").GetBoolean());
        Assert.True(json.RootElement.GetProperty("supportsFilamentControl").GetBoolean());
        Assert.True(json.RootElement.GetProperty("supportsExtrusion").GetBoolean());
        Assert.True(json.RootElement.GetProperty("supportsDisableMotors").GetBoolean());
        Assert.True(json.RootElement.GetProperty("supportsZOffset").GetBoolean());
        Assert.False(json.RootElement.GetProperty("supportsZOffsetFirmwareSave").GetBoolean());
        Assert.True(json.RootElement.GetProperty("supportsHomingXY").GetBoolean());
        Assert.True(json.RootElement.GetProperty("supportsHomingZ").GetBoolean());
        Assert.False(json.RootElement.GetProperty("supportsRelativeMovement").GetBoolean());
        Assert.False(json.RootElement.GetProperty("supportsAbsoluteMovement").GetBoolean());
        Assert.False(json.RootElement.GetProperty("supportsFilamentLoad").GetBoolean());
        Assert.False(json.RootElement.GetProperty("supportsFilamentUnload").GetBoolean());
        Assert.False(json.RootElement.GetProperty("supportsFilamentChange").GetBoolean());
        Assert.Equal(3, json.RootElement.GetProperty("supportedAxes").GetArrayLength());
        JsonElement safety = json.RootElement.GetProperty("verifiedSafety");
        Assert.Equal(1, safety.GetProperty("contractVersion").GetInt32());
        Assert.Equal(
            "Unavailable",
            safety.GetProperty("discovery").GetProperty("state").GetString());
        Assert.Equal(
            "Unknown",
            safety.GetProperty("operations").GetProperty("absoluteMovement")
                .GetProperty("support").GetString());
    }

    [Fact]
    public void Deserialize_LegacyBroadFlags_DoNotInferSpecificOperations()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        options.Converters.Add(new JsonStringEnumConverter());
        const string payload = """
            {"printerId":"00000000-0000-0000-0000-000000000001","printerName":"old-server",
             "backend":"Moonraker","supportsMovement":true,"supportsTemperatureControl":true,
             "supportsFilamentControl":true,"supportsControlOperations":true}
            """;

        PrinterBackendCapabilitiesDto dto = Assert.IsType<PrinterBackendCapabilitiesDto>(
            JsonSerializer.Deserialize<PrinterBackendCapabilitiesDto>(payload, options));

        Assert.False(dto.SupportsRelativeMovement);
        Assert.False(dto.SupportsAbsoluteMovement);
        Assert.False(dto.SupportsExtrusion);
        Assert.False(dto.SupportsDisableMotors);
        Assert.False(dto.SupportsEmergencyStop);
        Assert.False(dto.SupportsZOffset);
        Assert.False(dto.SupportsZOffsetFirmwareSave);
        Assert.False(dto.SupportsHoming);
        Assert.False(dto.SupportsHomingXY);
        Assert.False(dto.SupportsHomingZ);
        Assert.False(dto.SupportsHotendTemperature);
        Assert.False(dto.SupportsBedTemperature);
        Assert.False(dto.SupportsFilamentLoad);
        Assert.False(dto.SupportsFilamentUnload);
        Assert.False(dto.SupportsFilamentChange);
        Assert.Empty(dto.SupportedAxes);
    }

    private sealed class PrusaMovementProbeHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = status;

        public bool FailNext { get; set; }

        public List<HttpMethod> Methods { get; } = [];

        public List<Uri> Uris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Methods.Add(request.Method);
            Uris.Add(request.RequestUri!);
            if (FailNext)
            {
                FailNext = false;
                throw new HttpRequestException("Simulated discovery connection loss.");
            }

            var response = new HttpResponseMessage(Status) { Content = new StringContent("") };
            return Task.FromResult(response);
        }
    }
}
