// <copyright file="PrusaConnectLocalCameraSnapshotServiceTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Net;
using System.Text;
using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Cameras;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Exercises the printer snapshot path in <see cref="PrintersService"/> with the real Prusa Connect
/// Local client over an emulated transport. All fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalCameraSnapshotServiceTests
{
    private const string DeviceA = "11111111-2222-4333-8444-555555555555";
    private const string DeviceB = "66666666-7777-4888-9999-aaaaaaaaaaaa";
    private const string Origin = "http://192.0.2.10:8080/";

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];

    private static readonly string SharedServerCameras = $$"""
        {"items":[
          {"device_id":"{{DeviceA}}","name":"cam-a","snapshot":true,"serving":true},
          {"device_id":"{{DeviceB}}","name":"cam-b","snapshot":true,"serving":true}
        ]}
        """;

    [Fact]
    public void ClientInterface_ExposesTheCapabilitiesThePrinterSnapshotPathRequires()
    {
        typeof(ISupportsPrinterCameraProfile).IsAssignableFrom(typeof(IPrusaConnectLocalClient)).Should().BeTrue();
        typeof(ISupportsTriggeredCameraSnapshot).IsAssignableFrom(typeof(IPrusaConnectLocalClient)).Should().BeTrue();
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_NoConfiguredCamera_ReadsOwnDeviceCameraWithOwnCredential()
    {
        Printer printerA = CreatePrinter(DeviceA, "token-a");
        using var pcl = new PclHandler(SharedServerCameras);
        using PrusaConnectLocalClient client = CreateClient(pcl);
        PrintersService service = CreateService(printerA, [], client, Mock.Of<IHttpClientFactory>());

        byte[]? image = await service.GetCameraSnapshotAsync(printerA.Id, CancellationToken.None);

        image.Should().Equal(Jpeg);
        pcl.Requests.Select(r => r.Uri.PathAndQuery).Should().Equal(
            $"/api/v1/cameras?device={DeviceA}",
            "/api/v1/cameras/cam-a/snapshot");
        pcl.Requests.Should().OnlyContain(r => r.Method == HttpMethod.Get && r.Bearer == "token-a");
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_PrintersOnSharedServer_NeverReadAnotherDevicesCamera()
    {
        Printer printerB = CreatePrinter(DeviceB, "token-b");
        string onlyDeviceACamera = $$"""{"items":[{"device_id":"{{DeviceA}}","name":"cam-a","snapshot":true,"serving":true}]}""";
        using var pcl = new PclHandler(onlyDeviceACamera);
        using PrusaConnectLocalClient client = CreateClient(pcl);
        PrintersService service = CreateService(printerB, [], client, Mock.Of<IHttpClientFactory>());

        byte[]? image = await service.GetCameraSnapshotAsync(printerB.Id, CancellationToken.None);

        image.Should().BeNull();
        pcl.Requests.Should().ContainSingle();
        pcl.Requests[0].Uri.PathAndQuery.Should().Be($"/api/v1/cameras?device={DeviceB}");
        pcl.Requests[0].Bearer.Should().Be("token-b");
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_ConfiguredCameraSnapshotUrl_TakesPriorityOverDeviceCameras()
    {
        Printer printer = CreatePrinter(DeviceA, "token-a");
        List<Camera> cameras =
        [
            new Camera
            {
                Id = Guid.NewGuid(),
                PrinterLinks = { new CameraPrinter { PrinterId = printer.Id, IsPrimary = true } },
                Name = "standalone",
                IsEnabled = true,
                Source = CameraSource.Standalone,
                SnapshotUrl = "http://camera.local/snapshot.jpg",
            },
        ];
        using var pcl = new PclHandler(SharedServerCameras);
        using PrusaConnectLocalClient client = CreateClient(pcl);
        using var direct = new PclHandler(SharedServerCameras);
        using var directHttp = new HttpClient(direct);
        var httpClients = new Mock<IHttpClientFactory>();
        httpClients.Setup(factory => factory.CreateClient(It.IsAny<string>())).Returns(directHttp);
        PrintersService service = CreateService(printer, cameras, client, httpClients.Object);

        byte[]? image = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        image.Should().Equal(Jpeg);
        pcl.Requests.Should().BeEmpty();
        direct.Requests.Should().ContainSingle().Which.Uri.AbsoluteUri.Should().Be("http://camera.local/snapshot.jpg");
    }

    [Fact]
    public async Task GetCameraSnapshotAsync_CameraModuleUnavailable_ReturnsNull()
    {
        Printer printer = CreatePrinter(DeviceA, "token-a");
        using var pcl = new PclHandler(cameraList: null);
        using PrusaConnectLocalClient client = CreateClient(pcl);
        PrintersService service = CreateService(printer, [], client, Mock.Of<IHttpClientFactory>());

        byte[]? image = await service.GetCameraSnapshotAsync(printer.Id, CancellationToken.None);

        image.Should().BeNull();
        pcl.Requests.Should().ContainSingle();
    }

    private static PrusaConnectLocalClient CreateClient(HttpMessageHandler handler) =>
        new(new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true);

    private static Printer CreatePrinter(string deviceId, string apiKey) => new()
    {
        Id = Guid.NewGuid(),
        Name = "synthetic-" + deviceId[..4],
        ServerUrl = Origin + "api/v1/devices/" + deviceId,
        BackendPort = 8080,
        Backend = (int)PrinterBackend.PrusaConnectLocal,
        Credential = new PrinterCredential { ApiKey = apiKey },
    };

    private static PrintersService CreateService(
        Printer printer,
        List<Camera> cameras,
        IPrusaConnectLocalClient client,
        IHttpClientFactory httpClients)
    {
        var printers = new Mock<IPrintersRepository>();
        printers.Setup(r => r.FindByIdWithIncludesAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var cameraRepository = new Mock<ICameraRepository>();
        cameraRepository.Setup(r => r.GetByPrinterIdAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(cameras);
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Printers).Returns(printers.Object);
        unitOfWork.Setup(u => u.Cameras).Returns(cameraRepository.Object);
        var backends = new Mock<IBackendClientFactory>();
        backends.Setup(f => f.GetClient(PrinterBackend.PrusaConnectLocal)).Returns(client);

        return new PrintersService(
            unitOfWork.Object,
            new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().Options),
            backends.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            httpClients,
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            Mock.Of<IPrinterStatusClientFactory>(),
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<Farm.Infrastructure.Services.Interfaces.ISpoolmanService>(),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<Farm.Infrastructure.Services.StorageManagement.IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>());
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string? Bearer);

    /// <summary>Emulates the camera endpoints; a null list emulates a server without the camera API.</summary>
    private sealed class PclHandler(string? cameraList) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization?.Parameter));
            if (request.RequestUri!.AbsolutePath.EndsWith("snapshot.jpg", StringComparison.Ordinal) ||
                request.RequestUri.AbsolutePath.EndsWith("/snapshot", StringComparison.Ordinal))
            {
                ByteArrayContent image = new(Jpeg);
                image.Headers.ContentType = new("image/jpeg");
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = image });
            }

            return Task.FromResult(cameraList is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(cameraList, Encoding.UTF8, "application/json"),
                });
        }
    }
}
