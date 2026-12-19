// <copyright file="PrusaConnectLocalCameraSyncTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using Farm.Backend.Plugin.PrusaConnectLocal;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Backend.Plugins.Tests.Backends;

/// <summary>
/// Proves camera synchronization never persists or broadcasts Prusa Connect Local cameras, so
/// camera names and addresses stay inside the snapshot path. All fixtures are synthetic.
/// </summary>
public sealed class PrusaConnectLocalCameraSyncTests
{
    [Fact]
    public async Task SyncPrinterAsync_PrusaConnectLocalPrinter_CreatesNoCameraRowAndBroadcastsNothing()
    {
        await using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options);
        await db.Database.EnsureCreatedAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "synthetic-pcl",
            ServerUrl = "http://192.0.2.10:8080/api/v1/devices/11111111-2222-4333-8444-555555555555",
            BackendPort = 8080,
            Backend = (int)PrinterBackend.PrusaConnectLocal,
            IsEnabled = true,
            Credential = new PrinterCredential { ApiKey = "token-a" },
        };

        using var handler = new NoRequestHandler();
        using var client = new PrusaConnectLocalClient(
            new HttpClient(handler), NullLogger<PrusaConnectLocalClient>.Instance, ownsHttpClient: true);
        var backends = new Mock<IBackendClientFactory>();
        backends.Setup(f => f.GetClient(PrinterBackend.PrusaConnectLocal)).Returns(client);
        var capabilities = new BackendCapabilityFactory(backends.Object, NullLogger<BackendCapabilityFactory>.Instance);
        var printers = new Mock<IPrintersRepository>();
        printers.Setup(r => r.FindByIdWithIncludesAsync(printer.Id, It.IsAny<CancellationToken>())).ReturnsAsync(printer);
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Printers).Returns(printers.Object);
        var hub = new Mock<IHubContext<PrinterHub>>(MockBehavior.Strict);
        var sut = new PrinterCameraSynchronizer(
            db,
            unitOfWork.Object,
            capabilities,
            backends.Object,
            Mock.Of<IPrinterStatusCacheReader>(),
            hub.Object,
            NullLogger<PrinterCameraSynchronizer>.Instance);

        PrinterCameraSyncResult result = await sut.SyncPrinterAsync(printer.Id, explicitRequest: true, CancellationToken.None);

        result.Created.Should().Be(0);
        result.Changed.Should().BeFalse();
        (await db.Cameras.CountAsync()).Should().Be(0);
        handler.RequestCount.Should().Be(0);
        hub.VerifyNoOtherCalls();
    }

    private sealed class NoRequestHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            throw new InvalidOperationException("Camera synchronization must not contact Prusa Connect Local.");
        }
    }
}
