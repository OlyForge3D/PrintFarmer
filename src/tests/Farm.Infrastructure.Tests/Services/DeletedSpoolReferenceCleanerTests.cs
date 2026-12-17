using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services;

public sealed class DeletedSpoolReferenceCleanerTests : IDisposable
{
    private const string CentralUrl = "http://spoolman.local";
    private readonly SqliteConnection _connection = AppDbTestHelpers.CreateOpenSqliteConnection();
    private readonly ServiceProvider _provider;
    private readonly Mock<IFilamentCoverageBroadcaster> _broadcaster = new();

    public DeletedSpoolReferenceCleanerTests()
    {
        AppDbTestHelpers.CreateContext(_connection, ensureCreated: true).Dispose();
        _provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connection))
            .BuildServiceProvider();
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_CentralBinding_ClearsSpoolMaterialAndColorAndBroadcasts()
    {
        (Guid printerId, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync("HTTP://SPOOLMAN.local/", 7, CancellationToken.None);

        Assert.Equal(1, cleared);
        Toolhead toolhead = await ReadToolheadAsync(toolheadId);
        Assert.Null(toolhead.CurrentSpoolId);
        Assert.Null(toolhead.CurrentMaterial);
        Assert.Null(toolhead.CurrentFilamentColor);
        _broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(printerId, FilamentCoverageChangeReasons.SpoolBinding, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_OtherSpoolAndMoonrakerNamespace_AreUntouched()
    {
        (_, Guid otherSpoolToolhead) = Seed(PrinterBackend.PrusaLink, spoolId: 8);
        (_, Guid moonrakerToolhead) = Seed(PrinterBackend.Moonraker, spoolId: 7);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None);

        Assert.Equal(0, cleared);
        Assert.Equal(8, (await ReadToolheadAsync(otherSpoolToolhead)).CurrentSpoolId);
        Toolhead moonraker = await ReadToolheadAsync(moonrakerToolhead);
        Assert.Equal(7, moonraker.CurrentSpoolId);
        Assert.Equal("PLA", moonraker.CurrentMaterial);
        _broadcaster.VerifyNoOtherCalls();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private DeletedSpoolReferenceCleaner Cleaner() => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        NullLogger<DeletedSpoolReferenceCleaner>.Instance,
        _broadcaster.Object);

    private async Task<Toolhead> ReadToolheadAsync(Guid toolheadId)
    {
        await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        return await db.Toolheads.AsNoTracking().SingleAsync(t => t.Id == toolheadId);
    }

    private (Guid PrinterId, Guid ToolheadId) Seed(PrinterBackend backend, int spoolId)
    {
        using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Maker {Guid.NewGuid():N}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Model", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"printer-{backend}-{spoolId}",
            ServerUrl = $"http://printer-{Guid.NewGuid():N}.local:7125",
            Backend = (int)backend,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
        };
        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Index = 0,
            Name = "T0",
            IsPrimary = true,
            CurrentSpoolId = spoolId,
            CurrentMaterial = "PLA",
            CurrentFilamentColor = "#111111",
        };
        printer.Toolheads.Add(toolhead);
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.SaveChanges();
        return (printer.Id, toolhead.Id);
    }
}
