using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Repositories.Queue;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Cost;
using Farm.Infrastructure.Services.FileManagement;
using Farm.Infrastructure.Services.Notifications;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.StorageManagement;
using Farm.Modules.PrintQueue.Services.PrintQueue;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Modules.PrintQueue.Tests.Services;

/// <summary>
/// #4120: a History rerun must send the revision of the reviewed history row as
/// <c>If-Match</c>, so the history projection has to carry the job's public ETag.
/// </summary>
public class PrintJobManagementServiceHistoryRerunRevisionTests
{
    [Fact]
    public async Task HistoryEntryRevision_IsAcceptedAsRerunIfMatchAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedCompletedJobAsync(db);
        PrintJobManagementService service = CreateService(db);

        QueueHistoryEntryDto entry = (await service.GetQueueHistoryAsync()).Entries.Single();
        db.ChangeTracker.Clear();
        byte[] persisted = (await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == original.Id)).RowVersion!;
        Assert.Equal(Convert.ToBase64String(persisted), entry.RowVersion);

        QueuedPrintJobDto rerun = await service.RerunJobAsync(entry.Id, "operator", entry.RowVersion);

        PrintJob created = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id != original.Id);
        Assert.Equal(rerun.Id, created.Id.ToString());
        Assert.Equal(PrintJobStatus.Queued, created.Status);
    }

    [Fact]
    public async Task HistoryEntryRevision_IsRejectedWithoutRequeueAfterJobChangesAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedCompletedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        string? reviewed = (await service.GetQueueHistoryAsync()).Entries.Single().RowVersion;
        db.ChangeTracker.Clear();
        Assert.True(await service.UpdateJobNotesAsync(original.Id.ToString(), "changed after review"));
        db.ChangeTracker.Clear();

        _ = await Assert.ThrowsAsync<QueueRevisionConflictException>(
            () => service.RerunJobAsync(original.Id.ToString(), "operator", reviewed));

        Assert.Equal(1, await db.PrintJobs.CountAsync());
    }

    [Fact]
    public async Task HistoryEntryRevision_IsOmittedForActiveJobsAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob active = await SeedCompletedJobAsync(db);
        active.Status = PrintJobStatus.Queued;
        db.PrintJobs.Update(active);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        byte[]? stored = (await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == active.Id)).RowVersion;
        Assert.NotNull(stored);
        Assert.NotEmpty(stored);

        QueueHistoryEntryDto entry = (await CreateService(db).GetQueueHistoryAsync(statuses: ["queued"])).Entries.Single();

        Assert.Equal(active.Id.ToString(), entry.Id);
        Assert.Null(entry.RowVersion);
    }

    private static async Task<PrintJob> SeedCompletedJobAsync(AppDbContext db)
    {
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = "history-benchy.gcode",
            Status = PrintJobStatus.Completed,
            Priority = (int)PrintJobPriority.Normal,
            CreatedAt = DateTime.UtcNow.AddHours(-2),
            UpdatedAt = DateTime.UtcNow.AddHours(-1),
            ActualStartTime = DateTime.UtcNow.AddHours(-2),
            ActualEndTime = DateTime.UtcNow.AddHours(-1),
        };
        db.PrintJobs.Add(job);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return job;
    }

    private static async Task<SqliteConnection> OpenAsync()
    {
        SqliteConnection connection = new("Data Source=:memory:");
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<AppDbContext> CreateContextAsync(SqliteConnection connection)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(connection)
            .Options;
        AppDbContext db = new(options);
        await db.Database.EnsureCreatedAsync();
        return db;
    }

    private static PrintJobManagementService CreateService(AppDbContext db)
    {
        Mock<IClientProxy> clientProxy = new();
        clientProxy.Setup(proxy => proxy.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        Mock<IHubClients> clients = new();
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(clientProxy.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);

        return new PrintJobManagementService(
            new EfPrintJobManagementRepository(db),
            NullLogger<PrintJobManagementService>.Instance,
            Mock.Of<IPrintersService>(),
            Mock.Of<IStoragePathService>(),
            hub.Object,
            Mock.Of<IStoredFileOperationsService>(),
            Mock.Of<IPrinterStatusCacheReader>(),
            notificationService: Mock.Of<INotificationService>(),
            retryService: null,
            printerStatusRefreshService: null,
            jobCostCalculationService: Mock.Of<IJobCostCalculationService>(),
            cameraSnapshotService: Mock.Of<ICameraSnapshotService>(),
            serviceScopeFactory: Mock.Of<IServiceScopeFactory>(),
            appDbContext: db,
            outboxSequenceAllocator: new DbOutboxSequenceAllocator(),
            queuePositionAllocator: new QueuePositionAllocator(db));
    }
}
