using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Farm.Slicer.Module.Tests.Data.Repositories;

/// <summary>
/// Issue #4377: linking an unscoped machine profile to a printer model must be a conditional,
/// single-statement update so concurrent imports cannot both claim the row and a stale snapshot
/// cannot overwrite concurrent changes. Uses a shared SQLite file with separate contexts.
/// </summary>
public sealed class EfMachineProfileRepositoryLinkTests : IAsyncDisposable
{
    private readonly string _databasePath =
        Path.Join(Path.GetTempPath(), $"printfarmer-machine-link-{Guid.NewGuid():N}.db");

    private string ConnectionString => $"Data Source={_databasePath};Cache=Shared;Default Timeout=10";

    /// <summary>
    /// Reproduces the interleaving from #4377 deterministically: both importers read the row as
    /// unlinked before either writes, then both attempt the link from their stale snapshots.
    /// </summary>
    [Fact]
    public async Task TryLinkToPrinterModelAsync_BothReadUnlinkedBeforeWriting_OnlyFirstLinkWins()
    {
        MachineProfile seeded = await SeedAsync(printerModelId: null);
        Guid firstModel = Guid.NewGuid();
        Guid secondModel = Guid.NewGuid();
        await using SlicerDbContext firstContext = CreateContext();
        await using SlicerDbContext secondContext = CreateContext();
        EfMachineProfileRepository firstRepo = new(firstContext);
        EfMachineProfileRepository secondRepo = new(secondContext);

        MachineProfile? firstSnapshot = await firstRepo.GetByIdAsync(seeded.Id);
        MachineProfile? secondSnapshot = await secondRepo.GetByIdAsync(seeded.Id);
        Assert.Null(firstSnapshot!.PrinterModelId);
        Assert.Null(secondSnapshot!.PrinterModelId);

        bool firstLinked = await firstRepo.TryLinkToPrinterModelAsync(firstSnapshot.Id, firstSnapshot.Hash, firstModel, DateTime.UtcNow);
        bool secondLinked = await secondRepo.TryLinkToPrinterModelAsync(secondSnapshot.Id, secondSnapshot.Hash, secondModel, DateTime.UtcNow);

        Assert.True(firstLinked);
        Assert.False(secondLinked);
        Assert.Equal(firstModel, (await ReadAsync(seeded.Id)).PrinterModelId);
    }

    [Fact]
    public async Task TryLinkToPrinterModelAsync_AlreadyLinked_DoesNotOverwrite()
    {
        Guid owner = Guid.NewGuid();
        MachineProfile seeded = await SeedAsync(printerModelId: owner);
        await using SlicerDbContext context = CreateContext();

        bool linked = await new EfMachineProfileRepository(context)
            .TryLinkToPrinterModelAsync(seeded.Id, seeded.Hash, Guid.NewGuid(), DateTime.UtcNow);

        Assert.False(linked);
        Assert.Equal(owner, (await ReadAsync(seeded.Id)).PrinterModelId);
    }

    [Fact]
    public async Task TryLinkToPrinterModelAsync_HashChangedSinceRead_LeavesConcurrentChangeIntact()
    {
        MachineProfile seeded = await SeedAsync(printerModelId: null);
        await using (SlicerDbContext concurrent = CreateContext())
        {
            MachineProfile row = await concurrent.MachineProfiles.SingleAsync(p => p.Id == seeded.Id);
            row.Hash = "hash-updated";
            row.Description = "updated concurrently";
            _ = await concurrent.SaveChangesAsync();
        }

        await using SlicerDbContext context = CreateContext();
        bool linked = await new EfMachineProfileRepository(context)
            .TryLinkToPrinterModelAsync(seeded.Id, seeded.Hash, Guid.NewGuid(), DateTime.UtcNow);

        Assert.False(linked);
        MachineProfile persisted = await ReadAsync(seeded.Id);
        Assert.Null(persisted.PrinterModelId);
        Assert.Equal("hash-updated", persisted.Hash);
        Assert.Equal("updated concurrently", persisted.Description);
    }

    [Fact]
    public async Task TryLinkToPrinterModelAsync_UnlinkedMatchingRow_LinksOnlyModelAndTimestamp()
    {
        MachineProfile seeded = await SeedAsync(printerModelId: null);
        Guid model = Guid.NewGuid();
        DateTime updatedAt = new(2026, 12, 24, 12, 0, 0, DateTimeKind.Utc);
        await using SlicerDbContext context = CreateContext();

        bool linked = await new EfMachineProfileRepository(context)
            .TryLinkToPrinterModelAsync(seeded.Id, seeded.Hash, model, updatedAt);

        Assert.True(linked);
        MachineProfile persisted = await ReadAsync(seeded.Id);
        Assert.Equal(model, persisted.PrinterModelId);
        Assert.Equal(updatedAt, persisted.UpdatedAt);
        Assert.Equal(seeded.Description, persisted.Description);
        Assert.Equal(seeded.RawJson, persisted.RawJson);
    }

    public ValueTask DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (File.Exists(_databasePath))
        {
            File.Delete(_databasePath);
        }

        return ValueTask.CompletedTask;
    }

    private async Task<MachineProfile> SeedAsync(Guid? printerModelId)
    {
        MachineProfile profile = new()
        {
            Id = Guid.NewGuid(),
            Name = "Acme Printer 0.4 nozzle",
            Manufacturer = "Acme",
            Description = "original",
            SlicerType = SlicerType.OrcaSlicer,
            Hash = "hash-original",
            RawJson = "{\"name\":\"Acme Printer 0.4 nozzle\"}",
            IsSystem = true,
            PrinterModelId = printerModelId,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        await using SlicerDbContext setup = CreateContext();
        _ = await setup.Database.EnsureCreatedAsync();
        _ = setup.MachineProfiles.Add(profile);
        _ = await setup.SaveChangesAsync();
        return profile;
    }

    private async Task<MachineProfile> ReadAsync(Guid id)
    {
        await using SlicerDbContext verification = CreateContext();
        return await verification.MachineProfiles.AsNoTracking().SingleAsync(p => p.Id == id);
    }

    private SlicerDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<SlicerDbContext>().UseSqlite(ConnectionString).Options);
}
