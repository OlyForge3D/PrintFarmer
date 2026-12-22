using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Discovery;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Web.Api.Tests.TestInfrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Services.Printers;

/// <summary>
/// Printer creation inside a caller-owned transaction must not announce a printer other connections cannot see
/// yet, or one that is rolled back (issue #4265, Prusa Connect Local enrolment).
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public sealed class PrinterCreationNotificationTests : IAsyncLifetime
{
    private readonly RecordingNotifier _notifier = new();
    private readonly RecordingCameraTrigger _cameras = new();
    private CustomWebApplicationFactory _baseFactory = null!;
    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> _factory = null!;
    private Guid _manufacturerId;
    private Guid _modelId;

    public async Task InitializeAsync()
    {
        _baseFactory = CustomWebApplicationFactory.CreateWithIsolatedDatabase();
        _factory = _baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            _ = services.AddSingleton<IQueueSubscriptionMembershipNotifier>(_notifier);
            _ = services.AddSingleton<IPrinterCameraSyncTrigger>(_cameras);
        }));
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "Notify Mfg" };
        PrinterModel model = new() { Id = Guid.NewGuid(), ManufacturerId = manufacturer.Id, Name = "Notify Model" };
        _ = db.Manufacturers.Add(manufacturer);
        _ = db.PrinterModels.Add(model);
        _ = await db.SaveChangesAsync();
        (_manufacturerId, _modelId) = (manufacturer.Id, model.Id);
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        _baseFactory.Dispose();
    }

    [Fact]
    public async Task CreatePrinter_WithoutCallerTransaction_NotifiesImmediately()
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        PrinterDto created = await scope.ServiceProvider.GetRequiredService<IPrintersService>()
            .CreatePrinterFromDtoAsync(Dto("Standalone", "http://192.0.2.31"), CancellationToken.None);

        _notifier.Calls.Should().Be(1);
        _cameras.Requests.Should().Equal(created.Id);
    }

    [Fact]
    public async Task CreatePrinter_InsideCallerTransaction_LeavesNotificationsToTheCaller()
    {
        await using AsyncServiceScope scope = _factory.Services.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();

        PrinterDto created = await scope.ServiceProvider.GetRequiredService<IPrintersService>()
            .CreatePrinterFromDtoAsync(Dto("In transaction", "http://192.0.2.32"), CancellationToken.None);
        await transaction.RollbackAsync();

        _notifier.Calls.Should().Be(0, "a rolled-back printer must never be announced");
        _cameras.Requests.Should().BeEmpty();
        db.ChangeTracker.Clear();
        (await db.Printers.AnyAsync(p => p.Id == created.Id)).Should().BeFalse();
    }

    private CreatePrinterFromDiscoveryDto Dto(string name, string url) => new()
    {
        Name = name,
        ServerUrl = url,
        BackendPort = 80,
        Backend = PrinterBackend.PrusaConnectLocal,
        ManufacturerId = _manufacturerId,
        ModelId = _modelId,
        IsEnabled = true,
    };

    private sealed class RecordingNotifier : IQueueSubscriptionMembershipNotifier
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task NotifyMembershipChangedAsync(CancellationToken ct = default)
        {
            _ = Interlocked.Increment(ref _calls);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingCameraTrigger : IPrinterCameraSyncTrigger
    {
        private readonly List<Guid> _requests = [];

        public IReadOnlyList<Guid> Requests
        {
            get
            {
                lock (_requests)
                {
                    return [.. _requests];
                }
            }
        }

        public void RequestSync(Guid printerId)
        {
            lock (_requests)
            {
                _requests.Add(printerId);
            }
        }
    }
}
