using System.Security.Cryptography;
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
/// History verifies a file selection, not the revision used for editing a job.
/// </summary>
public sealed class PrintJobManagementServiceHistoryRerunRevisionTests : IDisposable
{
    private readonly DirectoryInfo _library = Directory.CreateTempSubdirectory("pf-history-");
    private readonly byte[] _bytes = "; test print\nG1 X10 Y20\n"u8.ToArray();
    private const string FileUnavailable =
        "Original G-code unavailable or changed. Choose a file in the G-code library to queue a new print.";

    public void Dispose() => _library.Delete(recursive: true);

    [Theory]
    [InlineData(PrintJobStatus.Completed)]
    [InlineData(PrintJobStatus.Failed)]
    [InlineData(PrintJobStatus.Cancelled)]
    public async Task RerunFromHistory_NotesAndHarvestChanged_QueuesOnePinnedCopyAsync(PrintJobStatus status)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            job.Status = status;
            job.Copies = 3;
            job.CompletedCopies = 2;
        });
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        string oldEtag = Convert.ToBase64String(original.RowVersion!);

        Assert.True(await service.UpdateJobNotesAsync(original.Id.ToString(), "changed after review"));
        PrintJob edited = await db.PrintJobs.SingleAsync();
        edited.HarvestedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<QueueRevisionConflictException>(
            () => service.RerunJobAsync(original.Id.ToString(), "operator", oldEtag));
        Assert.Equal(reviewed, await ReviewAsync(service));

        QueuedPrintJobDto rerun = await service.RerunFromHistoryAsync(original.Id, "operator", reviewed);

        PrintJob created = await db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id != original.Id);
        Assert.Equal(rerun.Id, created.Id.ToString());
        Assert.Equal(PrintJobStatus.Queued, created.Status);
        Assert.Equal(1, created.Copies);
        Assert.Equal(0, created.CompletedCopies);
        Assert.Equal("operator", created.CreatorSubject);
        Assert.Equal(original.AssignedPrinterId, created.AssignedPrinterId);
        Assert.Equal(original.GcodeFileId, created.GcodeFileId);
        Assert.Equal(original.GcodeContentSha256, created.GcodeContentSha256);
        Assert.Equal(_bytes.LongLength, created.PinnedGcodeFileSizeBytes);
        Assert.Null(created.HarvestedAt);
        Assert.Null(created.Notes);
        Assert.Equal(created.Id, (await db.QueueDispatchOutbox.SingleAsync(
            row => row.EventType == QueueLifecycleEventWriter.EventTypeJobQueued)).AggregateId);

        await File.WriteAllBytesAsync(FilePath, "; replaced later\n"u8.ToArray());
        StoredGcodeIntegrityResult dispatchCheck = await CreateVerifier().VerifyAsync(
            original.GcodeFile!, created.GcodeContentSha256!, created.PinnedGcodeFileSizeBytes);
        Assert.False(dispatchCheck.Success);
    }

    [Fact]
    public async Task RerunFromHistory_CompletedCopy_RequiresTheSameOriginalBytesAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity first = await ReviewAsync(service);
        await service.RerunFromHistoryAsync(original.Id, "operator", first);
        PrintJob copy = await db.PrintJobs.SingleAsync(job => job.Id != original.Id);
        copy.Status = PrintJobStatus.Completed;
        await db.SaveChangesAsync();
        HistoryRerunIdentity reviewed = Assert.IsType<HistoryRerunIdentity>(
            (await service.GetQueueHistoryAsync()).Entries.Single(row => row.Id == copy.Id.ToString()).RerunIdentity);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RerunFromHistoryAsync(copy.Id, "operator", first));
        await File.WriteAllBytesAsync(FilePath, "; test print\nG1 X99 Y20\n"u8.ToArray());
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RerunFromHistoryAsync(copy.Id, "operator", reviewed));
        Assert.Equal(FileUnavailable, error.Message);
        Assert.Equal(2, await db.PrintJobs.CountAsync());

        await File.WriteAllBytesAsync(FilePath, _bytes);
        await service.RerunFromHistoryAsync(copy.Id, "operator", reviewed);
        PrintJob next = await db.PrintJobs.SingleAsync(job => job.Status == PrintJobStatus.Queued);
        Assert.Equal(original.GcodeContentSha256, next.GcodeContentSha256);
        Assert.Equal(original.AssignedPrinterId, next.AssignedPrinterId);
    }

    [Theory]
    [InlineData("missing checksum")]
    [InlineData("invalid checksum")]
    [InlineData("missing link")]
    [InlineData("missing file")]
    [InlineData("invalid path")]
    [InlineData("same size replacement")]
    [InlineData("replacement with updated library hash")]
    [InlineData("wrong pinned size")]
    [InlineData("different file selection")]
    public async Task RerunFromHistory_UnverifiableOriginal_RejectsWithoutQueueWriteAsync(string reason)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            switch (reason)
            {
                case "missing checksum":
                    job.GcodeContentSha256 = null;
                    break;
                case "invalid checksum":
                    job.GcodeContentSha256 += "-";
                    break;
                case "missing link":
                    job.GcodeFile = null;
                    break;
                case "wrong pinned size":
                    job.PinnedGcodeFileSizeBytes = 1;
                    break;
                case "invalid path":
                    job.GcodeFile!.FilePath = "..";
                    break;
            }
        });
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        if (reason == "missing file")
        {
            File.Delete(FilePath);
        }
        else if (reason is "same size replacement" or "replacement with updated library hash")
        {
            byte[] replacement = "; test print\nG1 X99 Y20\n"u8.ToArray();
            Assert.Equal(_bytes.Length, replacement.Length);
            await File.WriteAllBytesAsync(FilePath, replacement);
            if (reason == "replacement with updated library hash")
            {
                (await db.GcodeFiles.SingleAsync()).FileHash = Convert.ToHexString(SHA256.HashData(replacement));
                await db.SaveChangesAsync();
            }
        }
        else if (reason == "different file selection")
        {
            reviewed = reviewed with { FileVersion = "another-selection" };
        }

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RerunFromHistoryAsync(original.Id, "operator", reviewed));

        Assert.Equal(FileUnavailable, error.Message);
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RerunFromHistory_FileChangedDuringInsert_RollsBackJobAndOutboxAsync(bool delete)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        bool changed = false;
        db.SavedChanges += (_, _) =>
        {
            if (!db.PrintJobs.Local.Any(job => job.Id != original.Id && job.Status == PrintJobStatus.Queued))
            {
                return;
            }

            if (delete)
            {
                File.Delete(FilePath);
            }
            else
            {
                byte[] replacement = "; test print\nG1 X99 Y20\n"u8.ToArray();
                Assert.Equal(_bytes.Length, replacement.Length);
                File.WriteAllBytes(FilePath, replacement);
            }

            changed = true;
        };

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RerunFromHistoryAsync(original.Id, "operator", reviewed));

        Assert.True(changed);
        Assert.Equal(FileUnavailable, error.Message);
        await using AppDbContext persisted = await CreateContextAsync(connection);
        Assert.Equal(original.Id, (await persisted.PrintJobs.SingleAsync()).Id);
        Assert.Empty(await persisted.QueueDispatchOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("reassigned")]
    [InlineData("unassigned")]
    [InlineData("active")]
    [InlineData("printer configuration")]
    public async Task RerunFromHistory_TargetChanged_RequiresFreshReviewAsync(string change)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);
        PrintJob current = await db.PrintJobs.Include(job => job.AssignedPrinter).SingleAsync();
        switch (change)
        {
            case "reassigned":
                current.AssignedPrinter = db.Printers.Add(NewPrinter()).Entity;
                break;
            case "unassigned":
                current.AssignedPrinter = null;
                break;
            case "active":
                current.Status = PrintJobStatus.Queued;
                break;
            case "printer configuration":
                current.AssignedPrinter!.ConfigurationRevision++;
                break;
        }

        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<QueueRevisionConflictException>(
            () => service.RerunFromHistoryAsync(original.Id, "operator", reviewed));
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
        if (change == "reassigned")
        {
            QueuedPrintJobDto copy = await service.RerunFromHistoryAsync(original.Id, "operator", await ReviewAsync(service));
            Assert.Equal(current.AssignedPrinterId.ToString(), copy.AssignedPrinterId);
        }
        else if (change == "unassigned")
        {
            HistoryRerunIdentity refreshed = await ReviewAsync(service);
            await Assert.ThrowsAsync<QueueRevisionConflictException>(
                () => service.RerunFromHistoryAsync(original.Id, "operator", refreshed));
        }
    }

    [Fact]
    public async Task RerunFromHistory_PrinterChangedDuringVerification_DoesNotQueueAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        Mock<IStoredGcodeIntegrityVerifier> verifier = new();
        verifier.Setup(v => v.VerifyAsync(It.IsAny<GcodeFile>(), original.GcodeContentSha256!,
                _bytes.LongLength, It.IsAny<CancellationToken>()))
            .Returns(async (GcodeFile file, string digest, long? size, CancellationToken ct) =>
            {
                StoredGcodeIntegrityResult result = await CreateVerifier().VerifyAsync(file, digest, size, ct);
                (await db.PrintJobs.SingleAsync(ct)).AssignedPrinterId = null;
                await db.SaveChangesAsync(ct);
                return result;
            });
        PrintJobManagementService service = CreateService(db, verifier: verifier.Object);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        await Assert.ThrowsAsync<QueueRevisionConflictException>(
            () => service.RerunFromHistoryAsync(original.Id, "operator", reviewed));
        Assert.Equal(1, await db.PrintJobs.CountAsync());
        Assert.Empty(await db.QueueDispatchOutbox.ToListAsync());
    }

    [Theory]
    [InlineData("printer")]
    [InlineData("file")]
    [InlineData("job")]
    public async Task RerunFromHistory_SubmitDenied_DoesNotQueueAsync(string denied)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db);
        PrintJobManagementService service = CreateService(db, denied);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        await Assert.ThrowsAsync<KeyNotFoundException>(
            () => service.RerunFromHistoryAsync(original.Id, "operator", reviewed));
        Assert.Equal(1, await db.PrintJobs.CountAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RerunFromHistory_CalibrationJobOrArtifact_DoesNotQueueAsync(bool classified)
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob original = await SeedJobAsync(db, job =>
        {
            if (classified)
            {
                job.JobKind = JobKind.FilamentCalibration;
            }
            else
            {
                job.GcodeFile!.CalibrationAttemptId = Guid.NewGuid();
            }
        });
        PrintJobManagementService service = CreateService(db);
        HistoryRerunIdentity reviewed = await ReviewAsync(service);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RerunFromHistoryAsync(original.Id, "operator", reviewed));
        Assert.Contains("Calibration jobs cannot be rerun", error.Message, StringComparison.Ordinal);
        Assert.Equal(1, await db.PrintJobs.CountAsync());
    }

    [Fact]
    public async Task GetQueueHistory_ActiveJob_OmitsRerunIdentityAsync()
    {
        await using SqliteConnection connection = await OpenAsync();
        await using AppDbContext db = await CreateContextAsync(connection);
        PrintJob active = await SeedJobAsync(db, job => job.Status = PrintJobStatus.Queued);

        QueueHistoryEntryDto entry = (await CreateService(db).GetQueueHistoryAsync(statuses: ["queued"])).Entries.Single();

        Assert.Equal(active.Id.ToString(), entry.Id);
        Assert.Null(entry.RerunIdentity);
    }

    private static async Task<HistoryRerunIdentity> ReviewAsync(PrintJobManagementService service) =>
        Assert.IsType<HistoryRerunIdentity>((await service.GetQueueHistoryAsync()).Entries.Single().RerunIdentity);

    private string FilePath => Path.Join(_library.FullName, "prints", "stored.gcode");

    private static Printer NewPrinter()
    {
        Manufacturer maker = new() { Id = Guid.NewGuid(), Name = $"Maker-{Guid.NewGuid():N}" };
        return new Printer
        {
            Name = "History printer",
            ServerUrl = $"http://test-{Guid.NewGuid():N}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            Manufacturer = maker,
            Model = new PrinterModel { Manufacturer = maker, Name = "History model" },
        };
    }

    private async Task<PrintJob> SeedJobAsync(AppDbContext db, Action<PrintJob>? configure = null)
    {
        _library.CreateSubdirectory("prints");
        await File.WriteAllBytesAsync(FilePath, _bytes);
        string digest = Convert.ToHexString(SHA256.HashData(_bytes));
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = "history-benchy.gcode",
            AssignedPrinter = NewPrinter(),
            GcodeContentSha256 = digest,
            GcodeFile = new GcodeFile
            {
                Name = "history-benchy.gcode",
                FileName = "stored.gcode",
                FilePath = "/prints",
                Folder = new FolderNode { Path = "/prints", FolderType = "gcode" },
                FileHash = digest.ToLowerInvariant(),
                FileSizeBytes = _bytes.LongLength,
            },
            Status = PrintJobStatus.Completed,
            Priority = (int)PrintJobPriority.Normal,
            CreatedAt = DateTime.UtcNow.AddHours(-2),
            UpdatedAt = DateTime.UtcNow.AddHours(-1),
            ActualStartTime = DateTime.UtcNow.AddHours(-2),
            ActualEndTime = DateTime.UtcNow.AddHours(-1),
        };
        configure?.Invoke(job);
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

    private StoredGcodeIntegrityVerifier CreateVerifier() =>
        new(Mock.Of<IStoragePathService>(paths => paths.GetGcodeStorageDirectory() == _library.FullName));

    private PrintJobManagementService CreateService(
        AppDbContext db, string? denied = null, IStoredGcodeIntegrityVerifier? verifier = null)
    {
        Mock<IQueueResourceAuthorizationService> access = new();
        access.Setup(a => a.CanActorAccessJobAsync("operator", It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit,
            It.IsAny<CancellationToken>())).ReturnsAsync(denied != "job");
        access.Setup(a => a.CanActorAccessPrinterAsync("operator", It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit,
            It.IsAny<CancellationToken>())).ReturnsAsync(denied != "printer");
        access.Setup(a => a.CanActorAccessGcodeFileAsync("operator", It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit,
            It.IsAny<CancellationToken>())).ReturnsAsync(denied != "file");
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
            Mock.Of<IStoragePathService>(paths => paths.GetGcodeStorageDirectory() == _library.FullName),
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
            queuePositionAllocator: new QueuePositionAllocator(db),
            resourceAuthorization: access.Object,
            integrityVerifier: verifier ?? CreateVerifier());
    }
}
