// <copyright file="JobQueueRequestIdRaceTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Queue;
using Farm.Infrastructure.Services.Queue;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Queue;

/// <summary>
/// A lost standard request-ID create race must discard only that create's own writes, and
/// must only be reported as the winner's job when the failed save carried nothing else.
/// </summary>
[Trait("Category", "DbHeavy")]
public sealed class JobQueueRequestIdRaceTests : IDisposable
{
    private const string RequestId = "race-request-1";

    private readonly string _databasePath =
        Path.Combine(Path.GetTempPath(), $"queue-request-race-{Guid.NewGuid():N}.db");

    private readonly Guid _userId = Guid.NewGuid();

    private string ConnectionString => $"Data Source={_databasePath};Foreign Keys=False";

    public void Dispose()
    {
        using (SqliteConnection pooledConnection = new(ConnectionString))
        {
            SqliteConnection.ClearPool(pooledConnection);
        }

        File.Delete(_databasePath);
    }

    [Fact]
    public async Task LostRace_WithNoOtherPendingWork_ReturnsTheWinnersJobAsync()
    {
        Seed seed = await SeedAsync();
        Guid winnerId = Guid.Empty;
        await using AppDbContext db = CreateContext(new BeforeFirstSave(async () =>
            winnerId = (await QueueAsync(seed, CreateContext()))!.Id));

        JobQueuePrintJobDto? result = await CreateService(db, seed).AddJobToQueueAsync(
            Request(seed), _userId, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Id.Should().Be(winnerId);
        db.ChangeTracker.Entries()
            .Where(entry => entry.State != EntityState.Unchanged)
            .Should().BeEmpty("the losing insert must not survive in the shared context");
    }

    [Fact]
    public async Task LostRace_WithOtherPendingWork_FailsAndKeepsThatWorkPendingAsync()
    {
        Seed seed = await SeedAsync();
        await using AppDbContext db = CreateContext(new BeforeFirstSave(async () =>
            await QueueAsync(seed, CreateContext())));
        Manufacturer manufacturer = (await db.Manufacturers.FindAsync(seed.ManufacturerId))!;
        manufacturer.Name = "Renamed by the caller";

        Func<Task> act = async () => await CreateService(db, seed).AddJobToQueueAsync(
            Request(seed), _userId, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        db.Entry(manufacturer).State.Should().Be(EntityState.Modified);
        manufacturer.Name.Should().Be("Renamed by the caller");
        db.ChangeTracker.Entries<PrintJob>().Should().BeEmpty();
    }

    [Fact]
    public async Task UnrelatedSaveFailure_IsNotTreatedAsALostRaceAsync()
    {
        Seed seed = await SeedAsync();
        DbUpdateException failure = new(
            "save failed",
            new SqliteException("FOREIGN KEY constraint failed", 19, 787));
        await using AppDbContext db = CreateContext(new BeforeFirstSave(() => throw failure));
        Manufacturer manufacturer = (await db.Manufacturers.FindAsync(seed.ManufacturerId))!;
        manufacturer.Name = "Renamed by the caller";

        Func<Task> act = async () => await CreateService(db, seed).AddJobToQueueAsync(
            Request(seed), _userId, CancellationToken.None);

        (await act.Should().ThrowAsync<DbUpdateException>()).Which.Should().BeSameAs(failure);
        db.Entry(manufacturer).State.Should().Be(EntityState.Modified);
    }

    [Theory]
    [InlineData(2067, "UNIQUE constraint failed: PrintJobs.IdempotencyScope, PrintJobs.IdempotencyKey", true)]
    [InlineData(2067, "UNIQUE constraint failed: PrintJobs.Id", false)]
    [InlineData(1555, "UNIQUE constraint failed: PrintJobs.Id", false)]
    [InlineData(787, "FOREIGN KEY constraint failed", false)]
    public void IsRequestIdIndexViolation_MatchesOnlyTheRequestIdIndex(
        int extendedCode, string message, bool expected)
    {
        DbUpdateException exception = new("save failed", new SqliteException(message, 19, extendedCode));

        JobQueueService.IsRequestIdIndexViolation(exception).Should().Be(expected);
    }

    private AppDbContext CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(ConnectionString)
            .AddInterceptors(interceptors)
            .Options);

    private QueuePrintJobDto Request(Seed seed) => new()
    {
        GcodeFileId = seed.GcodeId,
        AssignedPrinterId = seed.PrinterId,
        JobKind = JobKind.Standard,
        IdempotencyKey = RequestId,
        Copies = 1,
        Priority = PrintJobPriority.Normal,
    };

    private async Task<JobQueuePrintJobDto?> QueueAsync(Seed seed, AppDbContext db)
    {
        await using (db)
        {
            return await CreateService(db, seed).AddJobToQueueAsync(Request(seed), _userId, CancellationToken.None);
        }
    }

    private static JobQueueService CreateService(AppDbContext db, Seed seed)
    {
        Mock<IQueueDataService> data = new();
        data.Setup(service => service.GetGcodeFileAsync(seed.GcodeId, It.IsAny<CancellationToken>()))
            .Returns(async () => await db.GcodeFiles.FindAsync(seed.GcodeId));
        data.Setup(service => service.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .Returns(async () => [(await db.Printers.FindAsync(seed.PrinterId))!]);

        return new JobQueueService(
            new EfQueueRepository(db),
            data.Object,
            NullLogger<JobQueueService>.Instance,
            db: db,
            positionAllocator: new QueuePositionAllocator(db));
    }

    private async Task<Seed> SeedAsync()
    {
        await using AppDbContext db = CreateContext();
        await db.Database.EnsureCreatedAsync();

        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "RaceMfr" };
        PrinterModel model = new() { Id = Guid.NewGuid(), ManufacturerId = manufacturer.Id, Name = "RaceModel" };
        GcodeFile gcode = new()
        {
            Id = Guid.NewGuid(),
            Name = "race.gcode",
            FileName = "race.gcode",
            FileHash = new string('e', 64),
            FileSizeBytes = 512,
            FilePath = "/gcode",
        };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "RacePrinter",
            ServerUrl = $"http://race-{Guid.NewGuid():N}",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            IsEnabled = true,
            IsAvailable = true,
        };
        db.AddRange(manufacturer, model, gcode, printer, new PrinterDispatchState { PrinterId = printer.Id });
        await db.SaveChangesAsync();

        return new Seed(manufacturer.Id, printer.Id, gcode.Id);
    }

    private sealed record Seed(Guid ManufacturerId, Guid PrinterId, Guid GcodeId);

    /// <summary>Runs <paramref name="action"/> once, just before the context's first save.</summary>
    private sealed class BeforeFirstSave(Func<Task> action) : SaveChangesInterceptor
    {
        private bool _ran;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_ran)
            {
                _ran = true;
                await action();
            }

            return result;
        }
    }
}
