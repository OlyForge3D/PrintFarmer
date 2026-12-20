using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.PrusaConnectLocal;
using Farm.Infrastructure.Services.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.Services.Printers.PrusaConnectLocal;

/// <summary>
/// Multi-instance coordination of Prusa Connect Local synchronization (issue #4265). Each simulated API instance
/// has its own coordinator, sync service and database connections over one shared SQLite file.
/// </summary>
public sealed class PrusaConnectLocalSyncCoordinationTests : IDisposable
{
    private const string OriginA = "http://192.0.2.10:8080";
    private const string OriginB = "http://192.0.2.20:8080";
    private static readonly Guid DeviceA = Guid.Parse("11111111-2222-4333-8444-555555555555");
    private static readonly Guid DeviceB = Guid.Parse("66666666-7777-4888-9999-aaaaaaaaaaaa");

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"pcl-sync-{Guid.NewGuid():N}.db");
    private readonly List<Instance> _instances = [];
    private Guid _manufacturerId;
    private Guid _modelId;

    public PrusaConnectLocalSyncCoordinationTests()
    {
        using AppDbContext db = CreateContext();
        _ = db.Database.EnsureCreated();

        // Like a server database, readers never block the lease holder's writes.
        _ = db.Database.ExecuteSqlRaw("PRAGMA journal_mode=WAL;");
        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "Prusa" };
        PrinterModel model = new() { Id = Guid.NewGuid(), Name = "MK4", ManufacturerId = manufacturer.Id };
        _ = db.Manufacturers.Add(manufacturer);
        _ = db.PrinterModels.Add(model);
        _ = db.SaveChanges();
        (_manufacturerId, _modelId) = (manufacturer.Id, model.Id);
    }

    public void Dispose()
    {
        foreach (Instance instance in _instances)
        {
            instance.Db.Dispose();
        }

        SqliteConnection.ClearAllPools();
        foreach (string file in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }
    }

    [Fact]
    public async Task ConcurrentSyncsOnTwoInstances_SameNewDevice_EnrolExactlyOnePrinter()
    {
        Guid serverId = await AddServerAsync(OriginA);
        Instance first = CreateInstance([Device(DeviceA, "SN-A")]);
        Instance second = CreateInstance([Device(DeviceA, "SN-A")]);
        first.Enroller.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<PrusaConnectLocalSyncResult?> firstSync = Task.Run(() => first.Sync.SyncAsync(serverId, default));
        await first.Enroller.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // SQLite waits for locks synchronously, so start the contender on its own thread.
        Task<PrusaConnectLocalSyncResult?> secondSync = Task.Run(() => second.Sync.SyncAsync(serverId, default));
        await Task.Delay(500);

        second.Directory.Calls.Should().Be(0, "the second instance must wait while the first holds the sync lease");
        first.Enroller.Hold.SetResult();
        PrusaConnectLocalSyncResult? firstResult = await firstSync.WaitAsync(TimeSpan.FromSeconds(60));
        PrusaConnectLocalSyncResult? secondResult = await secondSync.WaitAsync(TimeSpan.FromSeconds(60));

        firstResult!.Enrolled.Should().Be(1);
        secondResult!.Succeeded.Should().BeTrue();
        secondResult.Enrolled.Should().Be(0);
        second.Enroller.Calls.Should().Be(0);
        await using AppDbContext db = CreateContext();
        (await db.Printers.CountAsync()).Should().Be(1);
        PrusaConnectLocalDevice row = await db.PrusaConnectLocalDevices.SingleAsync();
        row.State.Should().Be(PrusaConnectLocalDeviceState.Enrolled);
        (await db.PrusaConnectLocalSyncLeases.SingleAsync()).OwnerId.Should().BeNull("both instances released the lease");
    }

    [Fact]
    public async Task ConcurrentSyncsOfDifferentServers_SameSerial_EnrolOnePrinterAndFlagTheOther()
    {
        Guid serverA = await AddServerAsync(OriginA);
        Guid serverB = await AddServerAsync(OriginB);
        Instance first = CreateInstance([Device(DeviceA, "SN-SHARED")]);
        Instance second = CreateInstance([Device(DeviceB, "SN-SHARED")]);
        first.Enroller.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<PrusaConnectLocalSyncResult?> firstSync = Task.Run(() => first.Sync.SyncAsync(serverA, default));
        await first.Enroller.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Task<PrusaConnectLocalSyncResult?> secondSync = Task.Run(() => second.Sync.SyncAsync(serverB, default));
        await Task.Delay(500);
        first.Enroller.Hold.SetResult();
        await Task.WhenAll(firstSync, secondSync).WaitAsync(TimeSpan.FromSeconds(60));

        second.Enroller.Calls.Should().Be(0);
        await using AppDbContext db = CreateContext();
        (await db.Printers.CountAsync()).Should().Be(1);
        PrusaConnectLocalDevice flagged = await db.PrusaConnectLocalDevices.SingleAsync(d => d.ServerId == serverB);
        flagged.State.Should().Be(PrusaConnectLocalDeviceState.AlreadyEnrolledElsewhere);
        flagged.PrinterId.Should().BeNull();
    }

    [Fact]
    public async Task ExpiredLeaseOfCrashedInstance_IsTakenOver_WhileALiveLeaseBlocks()
    {
        Guid serverId = await AddServerAsync(OriginA);
        await SetLeaseAsync(Guid.NewGuid(), DateTime.UtcNow.AddMinutes(10));
        Instance blocked = CreateInstance([Device(DeviceA, "SN-A")], interactiveWait: TimeSpan.FromMilliseconds(300));

        IReadOnlyList<PrusaConnectLocalSyncResult> skipped = await blocked.Sync.SyncAllEnabledAsync(default);
        PrusaConnectLocalSyncResult? busy = await blocked.Sync.SyncAsync(serverId, default);

        skipped.Should().BeEmpty("a background pass skips servers while another instance holds the lease");
        busy!.Succeeded.Should().BeFalse();
        busy.Error.Should().Be(PrusaConnectLocalServerSyncService.SyncBusy);
        blocked.Directory.Calls.Should().Be(0);
        Func<Task> delete = () => blocked.Servers.DeleteAsync(serverId, default);
        await delete.Should().ThrowAsync<PrusaConnectLocalSyncBusyException>();

        await SetLeaseAsync(Guid.NewGuid(), DateTime.UtcNow.AddSeconds(-1));
        PrusaConnectLocalSyncResult? recovered = await blocked.Sync.SyncAsync(serverId, default);

        recovered!.Succeeded.Should().BeTrue();
        recovered.Enrolled.Should().Be(1);
    }

    [Fact]
    public async Task LeaseExpiresAfterItsDuration_WhenTheHolderStopsRenewing()
    {
        await SetLeaseAsync(null, null);
        Instance holder = CreateInstance([]);
        Instance later = CreateInstance([], new OffsetTimeProvider(PrusaConnectLocalSyncCoordinator.DefaultLeaseDuration + TimeSpan.FromSeconds(1)));

        IPrusaConnectLocalSyncLease? held = await holder.Coordinator.TryAcquireAsync(TimeSpan.Zero, default);
        IPrusaConnectLocalSyncLease? takeover = await later.Coordinator.TryAcquireAsync(TimeSpan.Zero, default);

        held.Should().NotBeNull();
        takeover.Should().NotBeNull("an unrenewed lease cannot block other instances beyond its duration");
        await using AppDbContext db = CreateContext();
        await using (await db.Database.BeginTransactionAsync())
        {
            (await held!.FenceAsync(db, default)).Should().BeFalse("the token, not the clock, decides ownership");
        }

        held!.IsLost.Should().BeTrue();
        await held.DisposeAsync();
        (await db.PrusaConnectLocalSyncLeases.AsNoTracking().SingleAsync()).OwnerId.Should().Be(takeover!.OwnerId, "a lost lease never releases its successor's");
        await takeover.DisposeAsync();
        (await db.PrusaConnectLocalSyncLeases.AsNoTracking().SingleAsync()).OwnerId.Should().BeNull();
    }

    [Fact]
    public async Task LeaseTakenOverMidPass_StopsThePassWithoutWriting()
    {
        Guid serverId = await AddServerAsync(OriginA);
        Instance instance = CreateInstance([Device(DeviceA, "SN-A")]);
        Guid thief = Guid.NewGuid();
        instance.Directory.OnList = () => SetLeaseAsync(thief, DateTime.UtcNow.AddMinutes(1));

        PrusaConnectLocalSyncResult? result = await instance.Sync.SyncAsync(serverId, default);

        result!.Succeeded.Should().BeFalse();
        result.Error.Should().Be(PrusaConnectLocalServerSyncService.SyncInterrupted);
        instance.Enroller.Calls.Should().Be(0);
        await using AppDbContext db = CreateContext();
        (await db.Printers.CountAsync()).Should().Be(0);
        (await db.PrusaConnectLocalDevices.CountAsync()).Should().Be(0, "the listing was not written under a lost lease");
        PrusaConnectLocalServer server = await db.PrusaConnectLocalServers.SingleAsync();
        server.LastSyncAttemptAtUtc.Should().BeNull();
        (await db.PrusaConnectLocalSyncLeases.SingleAsync()).OwnerId.Should().Be(thief);
    }

    [Fact]
    public async Task EnrolmentInProgress_CannotBeTakenOver_EvenByAnInstanceThatSeesTheLeaseExpired()
    {
        Guid serverId = await AddServerAsync(OriginA);
        Instance first = CreateInstance([Device(DeviceA, "SN-A")]);
        first.Enroller.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        PrusaConnectLocalSyncCoordinator skewed = new(
            new Factory(CreateContext),
            NullLogger<PrusaConnectLocalSyncCoordinator>.Instance,
            new OffsetTimeProvider(TimeSpan.FromMinutes(5)))
        {
            ClaimTimeout = TimeSpan.FromSeconds(1),
        };

        Task<PrusaConnectLocalSyncResult?> sync = Task.Run(() => first.Sync.SyncAsync(serverId, default));
        await first.Enroller.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        IPrusaConnectLocalSyncLease? stolen = await Task.Run(() => skewed.TryAcquireAsync(TimeSpan.Zero, default));

        stolen.Should().BeNull("the enrolment's fence keeps the lease row locked until it commits");
        first.Enroller.Hold.SetResult();
        PrusaConnectLocalSyncResult? result = await sync.WaitAsync(TimeSpan.FromSeconds(60));
        result!.Enrolled.Should().Be(1);
        await using IPrusaConnectLocalSyncLease? after = await Task.Run(() => skewed.TryAcquireAsync(TimeSpan.Zero, default));
        after.Should().NotBeNull("the lease is free once the pass released it");
    }

    [Fact]
    public async Task Enrolment_AnnouncesThePrinterOnlyAfterCommit_AndNeverOnRollback()
    {
        Guid serverId = await AddServerAsync(OriginA);
        Instance instance = CreateInstance([Device(DeviceA, "SN-A"), Device(DeviceB, "SN-B")]);
        instance.Enroller.FailFor = DeviceB;
        List<int> visibleAtNotification = [];
        instance.Notifier.OnNotify = async () =>
        {
            await using AppDbContext other = CreateContext();
            visibleAtNotification.Add(await other.Printers.CountAsync());
        };

        PrusaConnectLocalSyncResult? result = await instance.Sync.SyncAsync(serverId, default);

        result!.Enrolled.Should().Be(1);
        visibleAtNotification.Should().Equal([1], "one notification, sent once the printer was visible to other connections");
        await using AppDbContext db = CreateContext();
        Guid printerId = (await db.Printers.SingleAsync()).Id;
        instance.Cameras.Requests.Should().Equal(printerId);
        (await db.PrusaConnectLocalDevices.SingleAsync(d => d.DeviceId == DeviceB)).State
            .Should().Be(PrusaConnectLocalDeviceState.EnrollmentFailed);
    }

    [Fact]
    public async Task HeldLease_IsRenewedPastItsDuration()
    {
        await SetLeaseAsync(null, null);
        PrusaConnectLocalSyncCoordinator holder = CreateCoordinator(leaseDuration: TimeSpan.FromMilliseconds(900));
        PrusaConnectLocalSyncCoordinator other = CreateCoordinator();

        await using IPrusaConnectLocalSyncLease? held = await holder.TryAcquireAsync(TimeSpan.Zero, default);
        await Task.Delay(TimeSpan.FromSeconds(2));
        IPrusaConnectLocalSyncLease? contender = await other.TryAcquireAsync(TimeSpan.Zero, default);

        contender.Should().BeNull("renewal keeps a live holder's lease from expiring");
        held!.IsLost.Should().BeFalse();
    }

    [Fact]
    public async Task LeaseHeldBeyondMaxHold_StopsRenewingAndRefusesWrites()
    {
        await SetLeaseAsync(null, null);
        PrusaConnectLocalSyncCoordinator holder = CreateCoordinator(
            leaseDuration: TimeSpan.FromMilliseconds(600),
            maxHold: TimeSpan.FromMilliseconds(300));
        PrusaConnectLocalSyncCoordinator other = CreateCoordinator();

        await using IPrusaConnectLocalSyncLease? held = await holder.TryAcquireAsync(TimeSpan.Zero, default);
        await Task.Delay(TimeSpan.FromSeconds(2));

        held!.IsLost.Should().BeTrue();
        await using IPrusaConnectLocalSyncLease? next = await other.TryAcquireAsync(TimeSpan.Zero, default);
        next.Should().NotBeNull("a stuck holder's lease expires once it stops renewing");
        await using AppDbContext db = CreateContext();
        await using (await db.Database.BeginTransactionAsync())
        {
            (await held.FenceAsync(db, default)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task ClaimFailure_IsReportedAsBusy()
    {
        PrusaConnectLocalSyncCoordinator broken = new(
            new Factory(() => throw new InvalidOperationException("database unavailable")),
            NullLogger<PrusaConnectLocalSyncCoordinator>.Instance)
        {
            RetryDelay = TimeSpan.FromMilliseconds(20),
        };

        IPrusaConnectLocalSyncLease? lease = await broken.TryAcquireAsync(TimeSpan.FromMilliseconds(100), default);

        lease.Should().BeNull();
    }

    private PrusaConnectLocalSyncCoordinator CreateCoordinator(TimeSpan? leaseDuration = null, TimeSpan? maxHold = null) =>
        new(new Factory(CreateContext), NullLogger<PrusaConnectLocalSyncCoordinator>.Instance)
        {
            RetryDelay = TimeSpan.FromMilliseconds(50),
            LeaseDuration = leaseDuration ?? PrusaConnectLocalSyncCoordinator.DefaultLeaseDuration,
            MaxHold = maxHold ?? TimeSpan.FromMinutes(15),
        };

    private static PrusaConnectLocalDeviceInfo Device(Guid id, string serial) =>
        new(id, $"Printer {serial}", "MK4", serial, "6.2.0", true);

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(new SqliteConnectionStringBuilder { DataSource = _path, DefaultTimeout = 30 }.ToString())
            .Options);

    private Instance CreateInstance(
        IReadOnlyList<PrusaConnectLocalDeviceInfo> devices,
        TimeProvider? time = null,
        TimeSpan? interactiveWait = null)
    {
        AppDbContext db = CreateContext();
        FakeDirectory directory = new() { Devices = devices };
        FakeEnroller enroller = new(db, _manufacturerId, _modelId);
        PrusaConnectLocalSyncCoordinator coordinator = new(
            new Factory(CreateContext),
            NullLogger<PrusaConnectLocalSyncCoordinator>.Instance,
            time)
        {
            RetryDelay = TimeSpan.FromMilliseconds(50),
        };
        PassThroughProtector protector = new();
        RecordingNotifier notifier = new();
        RecordingCameraTrigger cameras = new();
        PrusaConnectLocalServerSyncService sync = new(
            db,
            protector,
            new NoSerialReader(),
            enroller,
            coordinator,
            NullLogger<PrusaConnectLocalServerSyncService>.Instance,
            directory,
            membershipNotifier: notifier,
            cameraSyncTrigger: cameras)
        {
            InteractiveWait = interactiveWait ?? TimeSpan.FromSeconds(30),
            BackgroundWait = TimeSpan.FromMilliseconds(200),
        };
        Instance instance = new(db, directory, enroller, notifier, cameras, coordinator, sync, new PrusaConnectLocalServerService(db, protector, coordinator)
        {
            LeaseWait = interactiveWait ?? TimeSpan.FromSeconds(30),
        });
        _instances.Add(instance);
        return instance;
    }

    private async Task<Guid> AddServerAsync(string origin)
    {
        await using AppDbContext db = CreateContext();
        PrusaConnectLocalServer server = new()
        {
            Id = Guid.NewGuid(),
            Name = origin,
            BaseUrl = origin,
            CreatedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        _ = db.PrusaConnectLocalServers.Add(server);
        _ = await db.SaveChangesAsync();
        return server.Id;
    }

    private async Task SetLeaseAsync(Guid? owner, DateTime? expiresAtUtc)
    {
        await using AppDbContext db = CreateContext();
        _ = await db.PrusaConnectLocalSyncLeases.ExecuteUpdateAsync(s => s
            .SetProperty(l => l.OwnerId, owner)
            .SetProperty(l => l.OwnerName, owner == null ? null : "other-instance")
            .SetProperty(l => l.ExpiresAtUtc, expiresAtUtc));
    }

    private sealed record Instance(
        AppDbContext Db,
        FakeDirectory Directory,
        FakeEnroller Enroller,
        RecordingNotifier Notifier,
        RecordingCameraTrigger Cameras,
        PrusaConnectLocalSyncCoordinator Coordinator,
        PrusaConnectLocalServerSyncService Sync,
        PrusaConnectLocalServerService Servers);

    private sealed class Factory(Func<AppDbContext> create) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => create();
    }

    private sealed class OffsetTimeProvider(TimeSpan offset) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + offset;
    }

    private sealed class RecordingNotifier : Farm.Infrastructure.Services.Queue.IQueueSubscriptionMembershipNotifier
    {
        public Func<Task>? OnNotify { get; set; }

        public async Task NotifyMembershipChangedAsync(CancellationToken ct = default)
        {
            if (OnNotify is not null)
            {
                await OnNotify();
            }
        }
    }

    private sealed class RecordingCameraTrigger : Farm.Infrastructure.Services.Cameras.IPrinterCameraSyncTrigger
    {
        public List<Guid> Requests { get; } = [];

        public void RequestSync(Guid printerId) => Requests.Add(printerId);
    }

    private sealed class PassThroughProtector : ISensitiveDataProtector
    {
        public string? Protect(string? plainText) => plainText;

        public string? Unprotect(string? protectedText) => protectedText;
    }

    private sealed class NoSerialReader : IPrinterSerialReader
    {
        public Task<string?> TryReadSerialAsync(Printer printer, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    private sealed class FakeDirectory : IPrusaConnectLocalDeviceDirectory
    {
        private int _calls;

        public IReadOnlyList<PrusaConnectLocalDeviceInfo> Devices { get; init; } = [];

        public Func<Task>? OnList { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public async Task<PrusaConnectLocalDeviceListing> ListDevicesAsync(Uri origin, string? apiKey, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _calls);
            if (OnList is not null)
            {
                await OnList();
            }

            return new PrusaConnectLocalDeviceListing(Devices, PrusaConnectLocalListingCompleteness.Complete);
        }
    }

    private sealed class FakeEnroller(AppDbContext db, Guid manufacturerId, Guid modelId) : IPrusaConnectLocalPrinterEnroller
    {
        private int _calls;

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource? Hold { get; set; }

        /// <summary>Adds the printer, then fails like an insert error, so the enrolment must roll back.</summary>
        public Guid? FailFor { get; set; }

        public int Calls => Volatile.Read(ref _calls);

        public async Task<Guid> EnrollAsync(PrusaConnectLocalEnrollmentRequest request, CancellationToken ct)
        {
            _ = Interlocked.Increment(ref _calls);
            _ = Entered.TrySetResult();
            if (Hold is not null)
            {
                await Hold.Task.WaitAsync(ct);
            }

            Printer printer = new()
            {
                Id = Guid.NewGuid(),
                Name = request.Device.Name ?? "Prusa",
                ServerUrl = PrusaConnectLocalDeviceUrl.Build(request.Origin, request.Device.DeviceId),
                BackendPort = request.Origin.Port,
                Backend = (int)PrinterBackend.PrusaConnectLocal,
                ManufacturerId = manufacturerId,
                ModelId = modelId,
            };
            _ = db.Printers.Add(printer);
            _ = await db.SaveChangesAsync(ct);
            if (FailFor == request.Device.DeviceId)
            {
                throw new DbUpdateException("synthetic failure after insert");
            }

            return printer.Id;
        }
    }
}
