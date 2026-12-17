using System.Data.Common;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Cameras;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.StorageManagement;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Cameras;

public sealed class CameraServiceNotificationRecoveryTests : IAsyncDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly NotificationReadInterceptor _interceptor = new();
    private readonly AppDbContext _db;
    private readonly Mock<IHubContext<PrinterHub>> _hub = new();
    private readonly List<CamerasUpdatedEvent> _notifications = [];

    public CameraServiceNotificationRecoveryTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(_interceptor)
            .Options);
        _db.Database.EnsureCreated();

        var clients = new Mock<IHubClients>();
        clients.Setup(c => c.Group(It.IsAny<string>())).Returns((string _) =>
        {
            var proxy = new Mock<IClientProxy>();
            proxy.Setup(p => p.SendCoreAsync(
                    It.IsAny<string>(),
                    It.IsAny<object?[]>(),
                    It.IsAny<CancellationToken>()))
                .Callback<string, object?[], CancellationToken>((_, args, _) =>
                    _notifications.Add((CamerasUpdatedEvent)args[0]!))
                .Returns(Task.CompletedTask);
            return proxy.Object;
        });
        _hub.Setup(h => h.Clients).Returns(clients.Object);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task UpdateAsync_FirstPrinterLinkReadFailsTwice_ContinuesNotifyingRemainingPrinter()
    {
        (Camera camera, Printer first, Printer second) = await AddCameraWithTwoPrintersAsync();

        CameraDto? updated = await CreateSut(failReadsAfterSave: 2)
            .UpdateAsync(camera.Id, new UpdateCameraDto { Description = "Committed update" }, CancellationToken.None);

        updated!.Description.Should().Be("Committed update");
        (await _db.Cameras.SingleAsync(c => c.Id == camera.Id)).Description.Should().Be("Committed update");
        _interceptor.LinkReadAttempts.Should().Be(3);
        _notifications.Select(n => n.PrinterId).Should().NotContain(first.Id);
        _notifications.Select(n => n.PrinterId).Should().Equal(second.Id);
        _notifications.Single().CameraIds.Should().Equal(camera.Id);
    }

    [Fact]
    public async Task UpdateAsync_FirstPrinterLinkReadRecoversOnRetry_NotifiesEveryPrinter()
    {
        (Camera camera, Printer first, Printer second) = await AddCameraWithTwoPrintersAsync();

        await CreateSut(failReadsAfterSave: 1)
            .UpdateAsync(camera.Id, new UpdateCameraDto { Description = "Committed update" }, CancellationToken.None);

        _interceptor.LinkReadAttempts.Should().Be(3);
        _notifications.Select(n => n.PrinterId).Should().Equal(first.Id, second.Id);
        _notifications.Should().OnlyContain(n => n.CameraIds.SequenceEqual(new[] { camera.Id }));
    }

    private CameraService CreateSut(int failReadsAfterSave)
    {
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Cameras).Returns(new EfCameraRepository(_db));
        unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(async ct =>
            {
                int saved = await _db.SaveChangesAsync(ct);
                _interceptor.FailNextLinkReads(failReadsAfterSave);
                return saved;
            });

        return new CameraService(
            unitOfWork.Object,
            _db,
            NullLogger<CameraService>.Instance,
            Mock.Of<IPrintersService>(),
            Mock.Of<IStoragePathService>(),
            _hub.Object);
    }

    private async Task<(Camera Camera, Printer First, Printer Second)> AddCameraWithTwoPrintersAsync()
    {
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Test manufacturer" };
        var model = new PrinterModel
        {
            Id = Guid.NewGuid(),
            Name = "Test model",
            ManufacturerId = manufacturer.Id,
        };
        var bedType = new BedType { Id = Guid.NewGuid(), Name = "Test bed" };
        _db.AddRange(manufacturer, model, bedType);
        await _db.SaveChangesAsync();

        Printer first = CreatePrinter("First", manufacturer.Id, model.Id, bedType.Id);
        Printer second = CreatePrinter("Second", manufacturer.Id, model.Id, bedType.Id);
        var camera = new Camera
        {
            Id = Guid.NewGuid(),
            Name = "Camera",
            Description = "Original",
            Source = CameraSource.Standalone,
            StreamUrl = "http://camera.local/stream",
            IsEnabled = true,
        };
        camera.PrinterLinks.Add(new CameraPrinter
        {
            CameraId = camera.Id,
            PrinterId = first.Id,
            IsPrimary = true,
            SortOrder = 0,
        });
        camera.PrinterLinks.Add(new CameraPrinter
        {
            CameraId = camera.Id,
            PrinterId = second.Id,
            IsPrimary = false,
            SortOrder = 1,
        });

        _db.AddRange(first, second, camera);
        await _db.SaveChangesAsync();
        return (camera, first, second);
    }

    private static Printer CreatePrinter(string name, Guid manufacturerId, Guid modelId, Guid bedTypeId) => new()
    {
        Id = Guid.NewGuid(),
        Name = name,
        ServerUrl = $"http://{name.ToLowerInvariant()}.local",
        IsEnabled = true,
        ManufacturerId = manufacturerId,
        ModelId = modelId,
        BedTypeId = bedTypeId,
    };

    private sealed class NotificationReadInterceptor : DbCommandInterceptor
    {
        private int _remainingFailures;
        private bool _armed;

        public int LinkReadAttempts { get; private set; }

        public void FailNextLinkReads(int count)
        {
            _remainingFailures = count;
            _armed = true;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed && command.CommandText.Contains("CameraPrinters", StringComparison.Ordinal))
            {
                LinkReadAttempts++;
                if (_remainingFailures > 0)
                {
                    _remainingFailures--;
                    return ValueTask.FromException<InterceptionResult<DbDataReader>>(
                        new InvalidOperationException("Simulated camera-link query failure"));
                }
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
