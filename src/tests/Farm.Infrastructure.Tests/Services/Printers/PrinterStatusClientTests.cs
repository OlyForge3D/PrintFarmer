using Farm.Backend.Plugin.Core;
using Farm.Backend.Plugin.Moonraker;
using Farm.Backend.Plugin.OctoPrint;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Backend.Plugin.Sdcp;
using Farm.Infrastructure.Contracts.Printers.Moonraker;
using Farm.Infrastructure.Contracts.Printers.OctoPrint;
using Farm.Infrastructure.Contracts.Printers.Sdcp;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Unit tests for IPrinterStatusClient implementations (Moonraker, PrusaLink, SDCP, OctoPrint).
/// Tests the abstraction layer for backend-specific printer status retrieval.
/// </summary>
public class PrinterStatusClientTests
{
    #region Helper Methods

    private static ManagedSpoolProviderHelper CreateSpoolProvider() =>
        new(
            Mock.Of<ISpoolmanStatusCache>(),
            NullLogger<ManagedSpoolProviderHelper>.Instance);

    private static PrinterStatusClientFactory CreateFactoryWithClients(
        IMoonrakerClient moonrakerClient,
        IPrusaLinkClient prusaLinkClient,
        ISdcpClient sdcpClient,
        IOctoPrintClient octoPrintClient,
        ICircuitBreakerService circuitBreaker,
        ILogger<PrinterStatusClientFactory> logger)
    {
        // Create status clients directly with properly typed loggers
        var spoolProvider = CreateSpoolProvider();
        var moonrakerStatusClient = new MoonrakerStatusClient(moonrakerClient, circuitBreaker, spoolProvider, NullLogger<MoonrakerStatusClient>.Instance);
        var prusaLinkStatusClient = new PrusaLinkStatusClient(prusaLinkClient, circuitBreaker, spoolProvider, NullLogger<PrusaLinkStatusClient>.Instance);
        var sdcpStatusClient = new SdcpStatusClient(sdcpClient, circuitBreaker, spoolProvider, NullLogger<SdcpStatusClient>.Instance);
        var octoPrintStatusClient = new OctoPrintStatusClient(octoPrintClient, circuitBreaker, spoolProvider, NullLogger<OctoPrintStatusClient>.Instance);

        // Create a service collection and register all dependencies
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(logger);
        services.AddSingleton(circuitBreaker);
        services.AddSingleton(moonrakerClient);
        services.AddSingleton(prusaLinkClient);
        services.AddSingleton(sdcpClient);
        services.AddSingleton(octoPrintClient);
        services.AddSingleton(Mock.Of<ISpoolmanService>());
        services.AddSingleton(spoolProvider);

        // Register status clients - plugins would register these by their concrete type or a factory interface
        services.AddSingleton(moonrakerStatusClient);
        services.AddSingleton(prusaLinkStatusClient);
        services.AddSingleton(sdcpStatusClient);
        services.AddSingleton(octoPrintStatusClient);

        ServiceProvider serviceProvider = services.BuildServiceProvider();

        // Create mock extended plugins that will return the correct status client types
        var mockMoonrakerPlugin = new Mock<IExtendedBackendPlugin>();
        mockMoonrakerPlugin.Setup(p => p.BackendType).Returns("Moonraker");
        mockMoonrakerPlugin.Setup(p => p.DisplayName).Returns("Moonraker Backend");
        mockMoonrakerPlugin.Setup(p => p.Description).Returns("Klipper firmware backend via Moonraker API");
        mockMoonrakerPlugin.Setup(p => p.StatusClientType).Returns(typeof(MoonrakerStatusClient));
        mockMoonrakerPlugin.Setup(p => p.StatusClientInterfaceType).Returns(typeof(MoonrakerStatusClient));

        var mockPrusaLinkPlugin = new Mock<IExtendedBackendPlugin>();
        mockPrusaLinkPlugin.Setup(p => p.BackendType).Returns("PrusaLink");
        mockPrusaLinkPlugin.Setup(p => p.DisplayName).Returns("PrusaLink Backend");
        mockPrusaLinkPlugin.Setup(p => p.Description).Returns("Prusa printers via PrusaLink API");
        mockPrusaLinkPlugin.Setup(p => p.StatusClientType).Returns(typeof(PrusaLinkStatusClient));
        mockPrusaLinkPlugin.Setup(p => p.StatusClientInterfaceType).Returns(typeof(PrusaLinkStatusClient));

        var mockSdcpPlugin = new Mock<IExtendedBackendPlugin>();
        mockSdcpPlugin.Setup(p => p.BackendType).Returns("SDCP");
        mockSdcpPlugin.Setup(p => p.DisplayName).Returns("SDCP Backend");
        mockSdcpPlugin.Setup(p => p.Description).Returns("Simple Data Communication Protocol");
        mockSdcpPlugin.Setup(p => p.StatusClientType).Returns(typeof(SdcpStatusClient));
        mockSdcpPlugin.Setup(p => p.StatusClientInterfaceType).Returns(typeof(SdcpStatusClient));

        var mockOctoPrintPlugin = new Mock<IExtendedBackendPlugin>();
        mockOctoPrintPlugin.Setup(p => p.BackendType).Returns("OctoPrint");
        mockOctoPrintPlugin.Setup(p => p.DisplayName).Returns("OctoPrint Backend");
        mockOctoPrintPlugin.Setup(p => p.Description).Returns("OctoPrint printer management software");
        mockOctoPrintPlugin.Setup(p => p.StatusClientType).Returns(typeof(OctoPrintStatusClient));
        mockOctoPrintPlugin.Setup(p => p.StatusClientInterfaceType).Returns(typeof(OctoPrintStatusClient));

        // Create mock plugin registry that returns all extended plugins
        var mockPluginRegistry = new Mock<IBackendPluginRegistry>();
        mockPluginRegistry.Setup(r => r.GetAllExtendedPlugins())
            .Returns(new[]
            {
                mockMoonrakerPlugin.Object,
                mockPrusaLinkPlugin.Object,
                mockSdcpPlugin.Object,
                mockOctoPrintPlugin.Object
            });

        // Create the factory with mocked plugin registry and service provider
        var factory = new PrinterStatusClientFactory(serviceProvider, mockPluginRegistry.Object, logger);

        return factory;
    }

    private static (Mock<IMoonrakerClient> moonraker, Mock<ICircuitBreakerService> breaker, Mock<ILogger<PrinterStatusClientFactory>> logger)
        CreateMoonrakerMocks()
    {
        return (new Mock<IMoonrakerClient>(), new Mock<ICircuitBreakerService>(), new Mock<ILogger<PrinterStatusClientFactory>>());
    }

    private static (Mock<IPrusaLinkClient> prusa, Mock<ICircuitBreakerService> breaker, Mock<ILogger<PrinterStatusClientFactory>> logger)
        CreatePrusaLinkMocks()
    {
        return (new Mock<IPrusaLinkClient>(), new Mock<ICircuitBreakerService>(), new Mock<ILogger<PrinterStatusClientFactory>>());
    }

    private static (Mock<ISdcpClient> sdcp, Mock<ICircuitBreakerService> breaker, Mock<ILogger<PrinterStatusClientFactory>> logger)
        CreateSdcpMocks()
    {
        return (new Mock<ISdcpClient>(), new Mock<ICircuitBreakerService>(), new Mock<ILogger<PrinterStatusClientFactory>>());
    }

    private static (Mock<IOctoPrintClient> octoprint, Mock<ICircuitBreakerService> breaker, Mock<ILogger<PrinterStatusClientFactory>> logger)
        CreateOctoPrintMocks()
    {
        return (new Mock<IOctoPrintClient>(), new Mock<ICircuitBreakerService>(), new Mock<ILogger<PrinterStatusClientFactory>>());
    }

    #endregion

    #region Moonraker Status Client Tests

    [Fact]
    public async Task MoonrakerStatusClient_ManualSnapshot_DoesNotFetchCompositeStatus()
    {
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "Manual snapshot",
            Credential = PrinterCredential.FromApiKey("fixture-key"),
        };
        using var cancellation = new CancellationTokenSource();
        var observed = new PrinterStatusDto(printer.Id, true, "standby", X: 10, Y: 20, Z: 0);
        var backend = new Mock<IMoonrakerClient>(MockBehavior.Strict);
        backend.Setup(client => client.GetMovementStatusAsync(printer, cancellation.Token)).ReturnsAsync(observed);
        var breakers = new Mock<ICircuitBreakerService>(MockBehavior.Strict);
        var client = new MoonrakerStatusClient(
            backend.Object, breakers.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        PrinterStatusDto result = await client.GetMovementStatusAsync(printer, cancellation.Token);

        Assert.Same(observed, result);
        backend.Verify(value => value.GetMovementStatusAsync(printer, cancellation.Token), Times.Once);
        backend.Verify(value => value.GetCompositeStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        backend.VerifyNoOtherCalls();
        breakers.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MoonrakerStatusClient_FreshMovementSnapshot_ReplacesMotionOnly()
    {
        var printer = new Printer { Id = Guid.NewGuid(), Name = "Fresh snapshot", ServerUrl = "http://fixture.invalid" };
        var composite = new PrinterCompositeStatus(true, "printing", 0.5, "part.gcode", null, null, null,
            X: 999, Y: 999, Z: 999, HotendTemp: 200, BedTemp: 60, HotendTarget: 210, BedTarget: 65,
            PrintTimeLeftSeconds: 30, HomedAxes: "", HomedAxesObservedAtUtc: DateTime.UtcNow.AddHours(-1),
            SpeedFactorPercent: 125, FlowFactorPercent: 87.5);
        var telemetry = PrinterSafetyTelemetryDto.Empty with
        {
            HomedAxes = new SafetyAxesTelemetryFactDto(["x", "y", "z"], DateTime.UtcNow, 15, "snapshot"),
            CoordinateOriginOffsetMm = new SafetyVectorTelemetryFactDto(new(10, 20, 30), DateTime.UtcNow, 15, "snapshot"),
        };
        var movement = new PrinterStatusDto(printer.Id, true, "standby", X: 1, Y: 2, Z: 3,
            HomedAxes: "xyz", SafetyTelemetry: telemetry);
        var backend = new Mock<IMoonrakerClient>(MockBehavior.Strict);
        backend.Setup(client => client.GetCompositeStatusAsync(
                printer.BackendUrl,
                printer.Credential,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(composite);
        backend.Setup(client => client.GetMovementStatusAsync(printer, It.IsAny<CancellationToken>()))
            .ReturnsAsync(movement);
        var breakers = new Mock<ICircuitBreakerService>();
        breakers.Setup(service => service.GetCircuitBreaker(It.IsAny<string>(), null, null, null)).Returns(new CircuitBreaker());
        var client = new MoonrakerStatusClient(backend.Object, breakers.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        PrinterStatusDto status = await client.GetPrinterStatusAsync(printer, default);

        Assert.Equal("standby", status.State);
        Assert.Equal(1, status.X);
        Assert.Equal(2, status.Y);
        Assert.Equal(3, status.Z);
        Assert.Equal("xyz", status.HomedAxes);
        Assert.Same(telemetry, status.SafetyTelemetry);
        Assert.Equal(0.5, status.Progress);
        Assert.Equal("part.gcode", status.JobName);
        Assert.Equal(200, status.HotendTemp);
        Assert.Equal(60, status.BedTemp);
        Assert.Equal(30, status.PrintTimeLeftSeconds);
        Assert.Equal(125, status.SpeedFactorPercent);
        Assert.Equal(87.5, status.FlowFactorPercent);
        backend.Verify(client => client.GetMovementStatusAsync(printer, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MoonrakerStatusClient_MovementSnapshotFails_DoesNotReuseCompositeMotion()
    {
        var printer = new Printer { Id = Guid.NewGuid(), Name = "Missing snapshot", ServerUrl = "http://fixture.invalid" };
        var backend = new Mock<IMoonrakerClient>();
        backend.Setup(client => client.GetCompositeStatusAsync(
                printer.BackendUrl,
                printer.Credential,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterCompositeStatus(true, "standby", null, null, null, null, null, X: 10, Y: 20, Z: 30,
                SpeedFactorPercent: 125, FlowFactorPercent: 87.5));
        backend.Setup(client => client.GetMovementStatusAsync(printer, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Snapshot unavailable"));
        var breakers = new Mock<ICircuitBreakerService>();
        breakers.Setup(service => service.GetCircuitBreaker(It.IsAny<string>(), null, null, null)).Returns(new CircuitBreaker());
        var client = new MoonrakerStatusClient(backend.Object, breakers.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        PrinterStatusDto status = await client.GetPrinterStatusAsync(printer, default);

        Assert.False(status.IsOnline);
        Assert.Null(status.X);
        Assert.Null(status.Y);
        Assert.Null(status.Z);
        Assert.Null(status.HomedAxes);
        Assert.Null(status.SafetyTelemetry);
        Assert.Null(status.SpeedFactorPercent);
        Assert.Null(status.FlowFactorPercent);
    }

    [Fact]
    public void MoonrakerStatusClient_SupportsCorrectBackend()
    {
        // Arrange
        (Mock<IMoonrakerClient>? mockMoonraker, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateMoonrakerMocks();
        var client = new MoonrakerStatusClient(mockMoonraker.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        // Act & Assert
        Assert.Equal(PrinterBackend.Moonraker, client.SupportedBackend);
    }

    [Fact]
    public async Task MoonrakerStatusClient_GetPrinterStatusAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<IMoonrakerClient>? mockMoonraker, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateMoonrakerMocks();
        var client = new MoonrakerStatusClient(mockMoonraker.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.GetPrinterStatusAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task MoonrakerStatusClient_GetCameraStreamUrlAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<IMoonrakerClient>? mockMoonraker, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateMoonrakerMocks();
        var client = new MoonrakerStatusClient(mockMoonraker.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.GetCameraStreamUrlAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task MoonrakerStatusClient_IsCameraAvailableAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<IMoonrakerClient>? mockMoonraker, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateMoonrakerMocks();
        var client = new MoonrakerStatusClient(mockMoonraker.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.IsCameraAvailableAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task MoonrakerStatusClient_GetPrinterDtoAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<IMoonrakerClient>? mockMoonraker, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateMoonrakerMocks();
        var client = new MoonrakerStatusClient(mockMoonraker.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<MoonrakerStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.GetPrinterDtoAsync(null!, CancellationToken.None));
    }

    #endregion

    #region PrusaLink Status Client Tests

    [Fact]
    public void PrusaLinkStatusClient_SupportsCorrectBackend()
    {
        // Arrange
        (Mock<IPrusaLinkClient>? mockPrusa, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreatePrusaLinkMocks();
        var client = new PrusaLinkStatusClient(mockPrusa.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<PrusaLinkStatusClient>.Instance);

        // Act & Assert
        Assert.Equal(PrinterBackend.PrusaLink, client.SupportedBackend);
    }

    [Fact]
    public async Task PrusaLinkStatusClient_GetPrinterStatusAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<IPrusaLinkClient>? mockPrusa, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreatePrusaLinkMocks();
        var client = new PrusaLinkStatusClient(mockPrusa.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<PrusaLinkStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.GetPrinterStatusAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task PrusaLinkStatusClient_GetCameraStreamUrlAsync_ReturnsNull()
    {
        // Arrange
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "PrusaLink Printer",
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://prusa.local"
        };

        (Mock<IPrusaLinkClient>? mockPrusa, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreatePrusaLinkMocks();
        var client = new PrusaLinkStatusClient(mockPrusa.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<PrusaLinkStatusClient>.Instance);

        // Act
        string? result = await client.GetCameraStreamUrlAsync(printer, CancellationToken.None);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task PrusaLinkStatusClient_GetCameraSnapshotUrlAsync_ReturnsNull()
    {
        // Arrange
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "PrusaLink Printer",
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://prusa.local"
        };

        (Mock<IPrusaLinkClient>? mockPrusa, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreatePrusaLinkMocks();
        var client = new PrusaLinkStatusClient(mockPrusa.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<PrusaLinkStatusClient>.Instance);

        // Act
        string? result = await client.GetCameraSnapshotUrlAsync(printer, CancellationToken.None);

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task PrusaLinkStatusClient_IsCameraAvailableAsync_ReturnsFalse()
    {
        // Arrange
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "PrusaLink Printer",
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://prusa.local"
        };

        (Mock<IPrusaLinkClient>? mockPrusa, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreatePrusaLinkMocks();
        var client = new PrusaLinkStatusClient(mockPrusa.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<PrusaLinkStatusClient>.Instance);

        // Act
        bool result = await client.IsCameraAvailableAsync(printer, CancellationToken.None);

        // Assert
        Assert.False(result);
    }

    [Theory]
    [InlineData(true, 42, "42")]
    [InlineData(true, null, null)]
    [InlineData(false, 42, null)]
    public async Task PrusaLinkStatusClient_GetPrinterStatusAsync_CarriesOnlineJobRunId(bool online, int? jobId, string? expected)
    {
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "PrusaLink Printer",
            Backend = (int)PrinterBackend.PrusaLink,
            ServerUrl = "http://prusa.local"
        };
        (Mock<IPrusaLinkClient> mockPrusa, Mock<ICircuitBreakerService> mockBreaker, _) = CreatePrusaLinkMocks();
        mockBreaker.Setup(service => service.GetCircuitBreaker(It.IsAny<string>(), null, null, null)).Returns(new CircuitBreaker());
        mockPrusa
            .Setup(c => c.GetCompositeStatusAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrusaCompositeStatus(online, "BUSY", null, "part.gcode", null, null, null) { JobId = jobId });
        var client = new PrusaLinkStatusClient(mockPrusa.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<PrusaLinkStatusClient>.Instance);

        PrinterStatusDto status = await client.GetPrinterStatusAsync(printer, CancellationToken.None);

        Assert.Equal(expected, status.ActiveJobRunId);
    }

    #endregion

    #region SDCP Status Client Tests

    [Fact]
    public void SdcpStatusClient_SupportsCorrectBackend()
    {
        // Arrange
        (Mock<ISdcpClient>? mockSdcp, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateSdcpMocks();
        var client = new SdcpStatusClient(mockSdcp.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<SdcpStatusClient>.Instance);

        // Act & Assert
        Assert.Equal(PrinterBackend.SDCP, client.SupportedBackend);
    }

    [Fact]
    public async Task SdcpStatusClient_GetPrinterStatusAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<ISdcpClient>? mockSdcp, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateSdcpMocks();
        var client = new SdcpStatusClient(mockSdcp.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<SdcpStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.GetPrinterStatusAsync(null!, CancellationToken.None));
    }

    #endregion

    #region OctoPrint Status Client Tests

    [Fact]
    public void OctoPrintStatusClient_SupportsCorrectBackend()
    {
        // Arrange
        (Mock<IOctoPrintClient>? mockOcto, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateOctoPrintMocks();
        var client = new OctoPrintStatusClient(mockOcto.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<OctoPrintStatusClient>.Instance);

        // Act & Assert
        Assert.Equal(PrinterBackend.OctoPrint, client.SupportedBackend);
    }

    [Fact]
    public async Task OctoPrintStatusClient_GetPrinterStatusAsync_WithNullPrinter_ThrowsArgumentNullException()
    {
        // Arrange
        (Mock<IOctoPrintClient>? mockOcto, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateOctoPrintMocks();
        var client = new OctoPrintStatusClient(mockOcto.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<OctoPrintStatusClient>.Instance);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            client.GetPrinterStatusAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task OctoPrintStatusClient_GetCameraStreamUrlAsync_ReturnsNull()
    {
        // Arrange
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "OctoPrint Printer",
            Backend = (int)PrinterBackend.OctoPrint,
            ServerUrl = "http://octoprint.local"
        };

        (Mock<IOctoPrintClient>? mockOcto, Mock<ICircuitBreakerService>? mockBreaker, Mock<ILogger<PrinterStatusClientFactory>>? _) = CreateOctoPrintMocks();
        var client = new OctoPrintStatusClient(mockOcto.Object, mockBreaker.Object, CreateSpoolProvider(), NullLogger<OctoPrintStatusClient>.Instance);

        // Act
        string? result = await client.GetCameraStreamUrlAsync(printer, CancellationToken.None);

        // Assert
        Assert.Null(result);
    }

    #endregion

    #region Printer Status Client Factory Tests

    [Fact]
    public void PrinterStatusClientFactory_GetStatusClient_ReturnsMoonrakerClient()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act
        IPrinterStatusClient client = factory.GetStatusClient(PrinterBackend.Moonraker);

        // Assert
        Assert.NotNull(client);
        Assert.IsType<MoonrakerStatusClient>(client);
        Assert.Equal(PrinterBackend.Moonraker, client.SupportedBackend);
    }

    [Fact]
    public void PrinterStatusClientFactory_GetStatusClient_ReturnsPrusaLinkClient()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act
        IPrinterStatusClient client = factory.GetStatusClient(PrinterBackend.PrusaLink);

        // Assert
        Assert.NotNull(client);
        Assert.IsType<PrusaLinkStatusClient>(client);
        Assert.Equal(PrinterBackend.PrusaLink, client.SupportedBackend);
    }

    [Fact]
    public void PrinterStatusClientFactory_GetStatusClient_ReturnsSdcpClient()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act
        IPrinterStatusClient client = factory.GetStatusClient(PrinterBackend.SDCP);

        // Assert
        Assert.NotNull(client);
        Assert.IsType<SdcpStatusClient>(client);
        Assert.Equal(PrinterBackend.SDCP, client.SupportedBackend);
    }

    [Fact]
    public void PrinterStatusClientFactory_GetStatusClient_ReturnsOctoPrintClient()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act
        IPrinterStatusClient client = factory.GetStatusClient(PrinterBackend.OctoPrint);

        // Assert
        Assert.NotNull(client);
        Assert.IsType<OctoPrintStatusClient>(client);
        Assert.Equal(PrinterBackend.OctoPrint, client.SupportedBackend);
    }

    [Fact]
    public void PrinterStatusClientFactory_GetStatusClient_WithIntBackendValue_ReturnsMoonrakerClient()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act
        IPrinterStatusClient client = factory.GetStatusClient((int)PrinterBackend.Moonraker);

        // Assert
        Assert.NotNull(client);
        Assert.IsType<MoonrakerStatusClient>(client);
    }

    [Fact]
    public void PrinterStatusClientFactory_IsBackendSupported_ReturnsTrueForSupportedBackends()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act & Assert
        Assert.True(factory.IsBackendSupported(PrinterBackend.Moonraker));
        Assert.True(factory.IsBackendSupported(PrinterBackend.PrusaLink));
        Assert.True(factory.IsBackendSupported(PrinterBackend.SDCP));
        Assert.True(factory.IsBackendSupported(PrinterBackend.OctoPrint));
    }

    [Fact]
    public void PrinterStatusClientFactory_GetStatusClient_WithUnsupportedBackend_ThrowsArgumentException()
    {
        // Arrange
        var mockMoonraker = new Mock<IMoonrakerClient>();
        var mockPrusa = new Mock<IPrusaLinkClient>();
        var mockSdcp = new Mock<ISdcpClient>();
        var mockOcto = new Mock<IOctoPrintClient>();
        var mockCircuitBreaker = new Mock<ICircuitBreakerService>();
        var mockLogger = new Mock<ILogger<PrinterStatusClientFactory>>();

        PrinterStatusClientFactory factory = CreateFactoryWithClients(
            mockMoonraker.Object,
            mockPrusa.Object,
            mockSdcp.Object,
            mockOcto.Object,
            mockCircuitBreaker.Object,
            mockLogger.Object);

        // Act & Assert
        Assert.Throws<ArgumentException>(() =>
            factory.GetStatusClient((PrinterBackend)999));
    }

    #endregion
}
