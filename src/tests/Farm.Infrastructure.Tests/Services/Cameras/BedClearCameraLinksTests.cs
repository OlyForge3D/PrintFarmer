using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Cameras;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Cameras;

public sealed class BedClearCameraLinksTests : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly AppDbContext _db;
    private readonly Printer _linked = new() { Id = Guid.NewGuid(), Name = "Linked printer", ServerUrl = "http://linked-printer.invalid" };
    private readonly Printer _unlinked = new() { Id = Guid.NewGuid(), Name = "Unlinked printer", ServerUrl = "http://unlinked-printer.invalid" };
    private readonly Mock<ILogger> _logger = new();

    public BedClearCameraLinksTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Test manufacturer" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Test model", ManufacturerId = manufacturer.Id };
        foreach (Printer printer in new[] { _linked, _unlinked })
        {
            printer.ManufacturerId = manufacturer.Id;
            printer.ModelId = model.Id;
        }

        var camera = new Camera { Id = Guid.NewGuid(), Name = "Bed camera", CameraType = CameraType.Bed };
        _db.AddRange(manufacturer, model, _linked, _unlinked, camera);
        _db.Add(new CameraPrinter { PrinterId = _linked.Id, CameraId = camera.Id, IsPrimary = true });
        _db.SaveChanges();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BothVariants_ReportWhetherAnyCameraIsLinked(bool linked)
    {
        Guid printerId = linked ? _linked.Id : _unlinked.Id;

        (await BedClearCameraLinks.AnyAsync(_db, printerId, CancellationToken.None))
            .Should().Be(linked);
        (await BedClearCameraLinks.AnyOrAssumeLinkedAsync(_db, printerId, _logger.Object, CancellationToken.None))
            .Should().Be(linked);
        _logger.Invocations.Should().BeEmpty();
    }

    [Fact]
    public async Task LookupFailure_StrictVariantThrows_BestEffortVariantLogsAndAssumesLinked()
    {
        await _db.DisposeAsync();

        Func<Task> strict = () => BedClearCameraLinks.AnyAsync(_db, _unlinked.Id, CancellationToken.None);
        await strict.Should().ThrowAsync<ObjectDisposedException>();
        (await BedClearCameraLinks.AnyOrAssumeLinkedAsync(_db, _unlinked.Id, _logger.Object, CancellationToken.None))
            .Should().BeTrue();
        _logger.Verify(
            logger => logger.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) => state.ToString()!.Contains(_unlinked.Id.ToString())),
                It.IsAny<ObjectDisposedException>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task BestEffortVariant_PropagatesCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Func<Task> lookup = async () => await BedClearCameraLinks.AnyOrAssumeLinkedAsync(
            _db,
            _linked.Id,
            _logger.Object,
            cancelled.Token);

        await lookup.Should().ThrowAsync<OperationCanceledException>();
        _logger.Invocations.Should().BeEmpty();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
