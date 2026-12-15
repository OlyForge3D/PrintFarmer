using System.Text.Json;
using System.Text.Json.Serialization;
using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

public sealed class PrintersServiceTemperatureHistoryTests
{
    private static readonly PrinterTemperatureHistoryDto Stored = new(
        new DateTime(2026, 12, 14, 19, 30, 0, DateTimeKind.Utc), 1_000,
        [new PrinterTemperatureHistorySeriesDto("heater_bed", "Bed", PrinterSensorKind.Bed, [60d], [])]);

    [Fact]
    public async Task GetTemperatureHistoryAsync_CapableBackend_ReturnsStoredHistoryUsingThePrintersCredential()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        var backend = new Mock<IBackendClient>();
        backend.As<ISupportsTemperatureHistory>()
            .Setup(client => client.GetTemperatureHistoryAsync(printer.BackendUrl, printer.Credential, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Stored);

        PrinterTemperatureHistoryDto? result = await CreateService(db, printer, backend.Object)
            .GetTemperatureHistoryAsync(printer.Id, CancellationToken.None);

        Assert.Same(Stored, result);
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_BackendWithoutHistory_IsEmptyRatherThanAnError()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();

        PrinterTemperatureHistoryDto? result = await CreateService(db, printer, Mock.Of<IBackendClient>())
            .GetTemperatureHistoryAsync(printer.Id, CancellationToken.None);

        Assert.Same(PrinterTemperatureHistoryDto.Empty, result);
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_UnreachablePrinter_IsEmptySoTheChartKeepsCollecting()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        var backend = new Mock<IBackendClient>();
        backend.As<ISupportsTemperatureHistory>()
            .Setup(client => client.GetTemperatureHistoryAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        PrinterTemperatureHistoryDto? result = await CreateService(db, printer, backend.Object)
            .GetTemperatureHistoryAsync(printer.Id, CancellationToken.None);

        Assert.Same(PrinterTemperatureHistoryDto.Empty, result);
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_PrinterTimeout_IsEmptyWhileTheCallerIsStillWaiting()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        var backend = new Mock<IBackendClient>();
        backend.As<ISupportsTemperatureHistory>()
            .Setup(client => client.GetTemperatureHistoryAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("the printer did not answer", new TimeoutException()));

        PrinterTemperatureHistoryDto? result = await CreateService(db, printer, backend.Object)
            .GetTemperatureHistoryAsync(printer.Id, CancellationToken.None);

        Assert.Same(PrinterTemperatureHistoryDto.Empty, result);
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_CallerCancellation_StillPropagates()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        using var cts = new CancellationTokenSource();
        var backend = new Mock<IBackendClient>();
        backend.As<ISupportsTemperatureHistory>()
            .Setup(client => client.GetTemperatureHistoryAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                cts.Cancel();
                throw new OperationCanceledException(cts.Token);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateService(db, printer, backend.Object)
            .GetTemperatureHistoryAsync(printer.Id, cts.Token));
    }

    [Fact]
    public async Task GetTemperatureHistoryAsync_UnknownPrinter_ReturnsNull()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();

        Assert.Null(await CreateService(db, printer, Mock.Of<IBackendClient>())
            .GetTemperatureHistoryAsync(Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public void EmptyHistory_KeepsLatestSampleAtUtcAsAnExplicitNullOnTheWire()
    {
        var api = new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        string json = JsonSerializer.Serialize(PrinterTemperatureHistoryDto.Empty, api);

        Assert.Equal("""{"latestSampleAtUtc":null,"sampleIntervalMilliseconds":0,"series":[]}""", json);
    }

    private static AppDbContext CreateDbContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"TemperatureHistory_{Guid.NewGuid():N}").Options);

    private static Printer CreatePrinter() => new()
    {
        Id = Guid.NewGuid(),
        Name = "History fixture",
        ServerUrl = "http://printer.internal/",
        Backend = (int)PrinterBackend.Moonraker,
        ApiKey = "history-test-key",
    };

    private static PrintersService CreateService(AppDbContext db, Printer printer, IBackendClient backend)
    {
        var printersRepository = new Mock<IPrintersRepository>();
        printersRepository
            .Setup(repository => repository.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(work => work.Printers).Returns(printersRepository.Object);
        var backendFactory = new Mock<IBackendClientFactory>();
        backendFactory.Setup(factory => factory.GetClient(PrinterBackend.Moonraker)).Returns(backend);

        return new PrintersService(
            unitOfWork.Object,
            db,
            backendFactory.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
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
}
