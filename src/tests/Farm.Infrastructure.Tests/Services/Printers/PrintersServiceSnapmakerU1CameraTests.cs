using System.Net;
using Farm.Backend.Plugin.Moonraker;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Network;
using Farm.Infrastructure.Repositories.Cameras;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

public class PrintersServiceSnapmakerU1CameraTests
{
    [Fact]
    public async Task SaveWithBuddyCameraAsync_WhenRelayRemovalFails_LogsWarningAndRemovesCamera()
    {
        Printer printer = CreatePrinter("Prusa", "Buddy");
        Camera camera = new() { Id = Guid.NewGuid(), Name = "Buddy", Source = CameraSource.PrusaLink, StreamUrl = "rtsp://camera.example/live" };
        printer.Cameras.Add(camera);
        var relay = new Mock<IGo2RtcService>();
        relay.Setup(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        var logger = new Mock<ILogger<PrintersService>>();
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db, printer, [], CreateDetectionClient((null, null)).Object, relay: relay.Object, logger: logger.Object);

        await service.SaveWithBuddyCameraAsync(printer, "", CancellationToken.None);

        relay.Verify(r => r.RemoveStreamAsync(camera.Id, It.IsAny<CancellationToken>()), Times.Once);
        printer.BuddyCameraIp.Should().BeNull();
        logger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((value, _) => value.ToString()!.Contains("did not confirm removal")),
            It.IsAny<Exception?>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_PluginUnavailable_RetainsStoredDirectCameraFallback()
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        byte[] image = [0xff, 0xd8, 0xff, 0xd9];
        List<Camera> cameras =
        [
            new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printer.Id, IsPrimary = true } },
                Name = "camera",
                IsEnabled = true,
                Source = CameraSource.Moonraker,
                SnapshotUrl = "http://camera.local/snapshot.jpg",
            },
        ];
        var backendClients = new Mock<IBackendClientFactory>();
        backendClients.Setup(factory => factory.GetClient(PrinterBackend.Moonraker))
            .Throws(new InvalidOperationException("plugin unavailable"));
        using var handler = new SnapshotHandler(image);
        using var http = new HttpClient(handler);
        var httpClients = new Mock<IHttpClientFactory>();
        httpClients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(http);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db, printer, cameras, CreateDetectionClient((null, null)).Object, backendClients.Object, httpClients.Object);

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().Equal(image);
        handler.RequestUrl.Should().Be("http://camera.local/snapshot.jpg");
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_UsesPrimaryLinkedCameraBeforeLowerSortOrderSecondary()
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        byte[] image = [0xff, 0xd8, 0xff, 0xd9];
        List<Camera> cameras =
        [
            new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printer.Id, IsPrimary = false, SortOrder = 0 } },
                Name = "secondary",
                IsEnabled = true,
                SortOrder = -5,
                SnapshotUrl = "http://secondary.local/snapshot.jpg",
            },
            new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printer.Id, IsPrimary = true, SortOrder = 3 } },
                Name = "primary",
                IsEnabled = true,
                SortOrder = 10,
                SnapshotUrl = "http://primary.local/snapshot.jpg",
            },
        ];
        var backendClients = new Mock<IBackendClientFactory>();
        backendClients.Setup(factory => factory.GetClient(PrinterBackend.Moonraker))
            .Throws(new InvalidOperationException("plugin unavailable"));
        using var handler = new SnapshotHandler(image);
        using var http = new HttpClient(handler);
        var httpClients = new Mock<IHttpClientFactory>();
        httpClients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(http);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db, printer, cameras, CreateDetectionClient((null, null)).Object, backendClients.Object, httpClients.Object);

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().Equal(image);
        handler.RequestUrl.Should().Be("http://primary.local/snapshot.jpg");
    }

    [Theory]
    [InlineData(7125, "http://voron.local:7125/webcam/?action=snapshot", true)]
    [InlineData(7125, "HTTP://VORON.LOCAL:7125/webcam/?action=snapshot", true)]
    [InlineData(7125, "http://user@voron.local:7125/webcam/?action=snapshot", true)]
    [InlineData(80, "http://voron.local:80/webcam/?action=snapshot", true)]
    [InlineData(80, "http://voron.local/webcam/?action=snapshot", true)]
    [InlineData(7125, "http://camera.local/snapshot.jpg", false)]
    [InlineData(7125, "http://voron.local/webcam/?action=snapshot", false)]
    [InlineData(7125, "https://voron.local:7125/webcam/?action=snapshot", false)]
    [InlineData(7125, "http://voron.local.:7125/webcam/?action=snapshot", false)]
    [InlineData(7125, "http://voron.local.attacker.example:7125/snapshot.jpg", false)]
    public async Task GetCameraSnapshotAsync_ConfiguredCamera_SendsBackendApiKeyOnlyToBackendOrigin(int backendPort, string snapshotUrl, bool expectKey)
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        printer.BackendPort = backendPort;
        printer.ApiKey = "synthetic-backend-key";
        using var handler = new SnapshotHandler(Image);
        ConfiguredCameraFixture fixture = new(handler);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await fixture.CreateAsync(db, printer, snapshotUrl);

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().Equal(Image);
        fixture.HttpClients.Verify(factory => factory.CreateClient("VettedEgress"), Times.Once);
        handler.RequestCount.Should().Be(1);
        handler.PinnedHost.Should().Be(FakeEgressGuard.PinnedAddress.ToString(), "the request must connect to the vetted address");
        if (expectKey)
        {
            handler.ApiKey.Should().Be("synthetic-backend-key");
        }
        else
        {
            handler.ApiKey.Should().BeNull("the backend credential must not reach a camera on another origin");
        }
    }

    [Theory]
    [InlineData("http://192.0.2.10", "http://octopi.local:80/webcam/?action=snapshot", true)]
    [InlineData("http://192.0.2.10", "http://octopi.local/webcam/?action=snapshot", true)]
    [InlineData("http://192.0.2.99", "http://octopi.local/webcam/?action=snapshot", false)]
    [InlineData("http://192.0.2.10", "http://octopi.local:8080/webcam/?action=snapshot", false)]
    [InlineData("http://192.0.2.10", "https://octopi.local/webcam/?action=snapshot", false)]
    [InlineData("http://192.0.2.10", "http://other.local/webcam/?action=snapshot", false)]
    [InlineData("https://192.0.2.10", "http://octopi.local/webcam/?action=snapshot", false)]
    public async Task GetCameraSnapshotAsync_OriginalHostname_SendsKeyOnlyWhenItResolvesToTheBackendAddress(
        string serverUrl, string snapshotUrl, bool expectKey)
    {
        // Creation stores the resolved IP in ServerUrl and the entered hostname in OriginalServerUrl.
        Printer printer = CreatePrinter("Voron", "V2.4");
        printer.ServerUrl = serverUrl;
        printer.OriginalServerUrl = "http://octopi.local";
        printer.BackendPort = 80;
        printer.ApiKey = "synthetic-backend-key";
        using var handler = new SnapshotHandler(Image);
        ConfiguredCameraFixture fixture = new(handler);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await fixture.CreateAsync(db, printer, snapshotUrl);

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().Equal(Image);
        if (expectKey)
        {
            handler.ApiKey.Should().Be("synthetic-backend-key");
        }
        else
        {
            handler.ApiKey.Should().BeNull("the hostname must be the backend's and still resolve to the stored backend address");
        }
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_ConfiguredCameraDeniedByEgressGuard_SendsNoRequest()
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        printer.ApiKey = "synthetic-backend-key";
        using var handler = new SnapshotHandler(Image);
        ConfiguredCameraFixture fixture = new(handler, new FakeEgressGuard(allow: false));
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await fixture.CreateAsync(db, printer, "http://voron.local:7125/webcam/?action=snapshot");

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().BeNull();
        handler.RequestCount.Should().Be(0);
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_ConfiguredCameraRedirect_IsNotFollowed()
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        printer.ApiKey = "synthetic-backend-key";
        using var handler = new SnapshotHandler(Image, System.Net.HttpStatusCode.Found, "http://camera.local/elsewhere.jpg");
        ConfiguredCameraFixture fixture = new(handler);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await fixture.CreateAsync(db, printer, "http://voron.local:7125/webcam/?action=snapshot");

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().BeNull();
        handler.RequestCount.Should().Be(1, "a redirect must not be followed with the backend credential");
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_ConfiguredCameraOversizedBody_ReturnsNull()
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        using var handler = new SnapshotHandler(new byte[(32 * 1024 * 1024) + 1]);
        ConfiguredCameraFixture fixture = new(handler);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await fixture.CreateAsync(db, printer, "http://camera.local/snapshot.jpg");

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_NoEgressGuard_FailsClosed()
    {
        Printer printer = CreatePrinter("Voron", "V2.4");
        using var handler = new SnapshotHandler(Image);
        ConfiguredCameraFixture fixture = new(handler, egressGuardPresent: false);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await fixture.CreateAsync(db, printer, "http://camera.local/snapshot.jpg");

        byte[]? result = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        result.Should().BeNull();
        handler.RequestCount.Should().Be(0);
    }
    private static Mock<ISupportsConfiguredCameraDetection> CreateDetectionClient((string? StreamUrl, string? SnapshotUrl) urls)
    {
        var detection = new Mock<ISupportsConfiguredCameraDetection>();
        detection
            .Setup(c => c.DetectConfiguredCameraUrlsAsync(It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(urls);
        return detection;
    }

    private static Printer CreatePrinter(string manufacturerName, string modelName)
    {
        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = manufacturerName };
        PrinterModel model = new() { Id = Guid.NewGuid(), Name = modelName, Manufacturer = manufacturer, ManufacturerId = manufacturer.Id };
        return new Printer
        {
            Id = Guid.NewGuid(),
            Name = modelName,
            ServerUrl = manufacturerName == "Snapmaker" ? "http://u1.local" : "http://voron.local",
            Backend = (int)PrinterBackend.Moonraker,
            BackendPort = manufacturerName == "Snapmaker" ? 80 : 7125,
            FrontendPort = 80,
            Manufacturer = manufacturer,
            ManufacturerId = manufacturer.Id,
            Model = model,
            ModelId = model.Id
        };
    }

    private static async Task<PrintersService> CreateServiceAsync(
        AppDbContext db,
        Printer printer,
        List<Camera> cameras,
        ISupportsConfiguredCameraDetection detectionClient,
        IBackendClientFactory? backendClients = null,
        IHttpClientFactory? httpClients = null,
        IGo2RtcService? relay = null,
        ILogger<PrintersService>? logger = null,
        bool withEgressGuard = true,
        IEgressGuard? egressGuard = null)
    {
        db.Printers.Add(printer);
        await db.SaveChangesAsync();

        var printersRepository = new Mock<IPrintersRepository>();
        printersRepository
            .Setup(r => r.FindByIdWithIncludesAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        printersRepository
            .Setup(r => r.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);

        var cameraRepository = new Mock<ICameraRepository>();
        cameraRepository
            .Setup(r => r.FindByPrinterIdAndSourceAsync(printer.Id, CameraSource.Moonraker, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => cameras.FirstOrDefault(c => c.Source == CameraSource.Moonraker));
        cameraRepository
            .Setup(r => r.GetByPrinterIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(cameras);
        cameraRepository
            .Setup(r => r.Add(It.IsAny<Camera>()))
            .Callback<Camera>(cameras.Add);

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Printers).Returns(printersRepository.Object);
        unitOfWork.Setup(u => u.Cameras).Returns(cameraRepository.Object);
        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var capabilityFactory = new Mock<IBackendCapabilityFactory>();
        ISupportsConfiguredCameraDetection? detectionOut = detectionClient;
        capabilityFactory
            .Setup(f => f.TryGetConfiguredCameraDetectionClient(PrinterBackend.Moonraker, out detectionOut))
            .Returns(true);

        var statusFactory = new Mock<IPrinterStatusClientFactory>();
        statusFactory
            .Setup(f => f.GetStatusClient(It.IsAny<int>()))
            .Throws(new InvalidOperationException("offline"));

        var backendFactory = new Mock<IBackendClientFactory>();
        backendFactory.Setup(factory => factory.GetClient(PrinterBackend.Moonraker))
            .Returns(new MoonrakerClient(
                new HttpClient(),
                NullLogger<MoonrakerClient>.Instance,
                new Farm.Infrastructure.Settings.BackendTimeoutSettings()));

        return new PrintersService(
            unitOfWork.Object,
            db,
            backendClients ?? backendFactory.Object,
            capabilityFactory.Object,
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            httpClients ?? Mock.Of<IHttpClientFactory>(),
            logger ?? NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            statusFactory.Object,
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<Farm.Infrastructure.Services.Interfaces.ISpoolmanService>(),
            relay ?? Mock.Of<IGo2RtcService>(),
            Mock.Of<Farm.Infrastructure.Services.StorageManagement.IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>(),
            egressGuard: withEgressGuard ? egressGuard ?? new FakeEgressGuard() : null);
    }

    private static readonly byte[] Image = [0xff, 0xd8, 0xff, 0xd9];

    private sealed class ConfiguredCameraFixture(SnapshotHandler handler, IEgressGuard? egressGuard = null, bool egressGuardPresent = true)
    {
        public Mock<IHttpClientFactory> HttpClients { get; } = new();

        public async Task<PrintersService> CreateAsync(AppDbContext db, Printer printer, string snapshotUrl)
        {
            List<Camera> cameras =
            [
                new Camera
                {
                    Id = Guid.NewGuid(),
                    PrinterLinks = { new CameraPrinter { PrinterId = printer.Id, IsPrimary = true } },
                    Name = "camera",
                    IsEnabled = true,
                    Source = CameraSource.Standalone,
                    SnapshotUrl = snapshotUrl,
                },
            ];
            var backendClients = new Mock<IBackendClientFactory>();
            backendClients.Setup(factory => factory.GetClient(PrinterBackend.Moonraker))
                .Throws(new InvalidOperationException("plugin unavailable"));
            HttpClients.Setup(factory => factory.CreateClient("VettedEgress")).Returns(() => new HttpClient(handler, disposeHandler: false));
            return await CreateServiceAsync(
                db,
                printer,
                cameras,
                CreateDetectionClient((null, null)).Object,
                backendClients.Object,
                HttpClients.Object,
                withEgressGuard: egressGuardPresent,
                egressGuard: egressGuard);
        }
    }

    private sealed class FakeEgressGuard(bool allow = true) : IEgressGuard
    {
        public static readonly IPAddress PinnedAddress = IPAddress.Parse("192.0.2.10");

        public Task<EgressCheckResult> CheckAsync(string url, CancellationToken ct = default) =>
            Task.FromResult(allow
                ? EgressCheckResult.Allow(new Uri(url), PinnedAddress)
                : EgressCheckResult.Deny("synthetic deny"));
    }

    private sealed class SnapshotHandler(
        byte[] image,
        System.Net.HttpStatusCode status = System.Net.HttpStatusCode.OK,
        string? location = null) : HttpMessageHandler
    {
        public string? RequestUrl { get; private set; }

        public string? PinnedHost { get; private set; }

        public string? ApiKey { get; private set; }

        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Uri uri = request.RequestUri!;
            PinnedHost = uri.Host;
            RequestUrl = $"{uri.Scheme}://{request.Headers.Host ?? uri.Authority}{uri.PathAndQuery}";
            ApiKey = request.Headers.TryGetValues("X-Api-Key", out IEnumerable<string>? values) ? string.Join(",", values) : null;
            HttpResponseMessage response = new(status) { Content = new ByteArrayContent(image) };
            if (location is not null)
            {
                response.Headers.Location = new Uri(location);
            }

            return Task.FromResult(response);
        }
    }
    private static AppDbContext CreateDbContext()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PrintersServiceSnapmakerU1CameraTests_{Guid.NewGuid():N}")
            .Options;

        return new AppDbContext(options);
    }
}
