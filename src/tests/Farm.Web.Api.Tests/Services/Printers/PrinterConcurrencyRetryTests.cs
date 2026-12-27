using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Farm.Web.Api.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Farm.Web.Api.Tests.Services.Printers;

/// <summary>
/// Integration tests for the concurrency retry logic in <see cref="PrintersService.SaveChangesWithRetryAsync"/>.
/// Verifies that user-initiated printer updates succeed even when a background service
/// concurrently modifies the same printer row (changing the RowVersion).
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class PrinterConcurrencyRetryTests : IAsyncLifetime
{
    private readonly CustomWebApplicationFactory _factory;
    private AsyncServiceScope _scope;
    private IPrintersService _printersService = null!;
    private AppDbContext _dbContext = null!;

    public PrinterConcurrencyRetryTests()
    {
        _factory = CustomWebApplicationFactory.CreateWithIsolatedDatabase();
    }

    public async Task InitializeAsync()
    {
        _scope = _factory.Services.CreateAsyncScope();
        _dbContext = _scope.ServiceProvider.GetRequiredService<AppDbContext>();
        _printersService = _scope.ServiceProvider.GetRequiredService<IPrintersService>();
        await Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _scope.DisposeAsync();
        _factory?.Dispose();
    }

    private async Task<(Guid ManufacturerId, Guid ModelId)> SeedCatalogAsync()
    {
        await using AsyncServiceScope seedScope = _factory.Services.CreateAsyncScope();
        AppDbContext seedDb = seedScope.ServiceProvider.GetRequiredService<AppDbContext>();

        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();

        seedDb.Manufacturers.Add(new Manufacturer { Id = manufacturerId, Name = "ConcurrencyTest Mfg" });
        seedDb.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = manufacturerId, Name = "ConcurrencyTest Model" });
        await seedDb.SaveChangesAsync();

        return (manufacturerId, modelId);
    }

    [Fact]
    public async Task SaveChangesWithRetryAsync_ConcurrentRowVersionChange_RetriesAndSucceeds()
    {
        // Arrange: seed catalog and create a printer
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "Retry Test Printer",
            ServerUrl = "http://192.168.1.50",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();

        // Load the printer with tracking (simulates what the PUT endpoint does)
        Printer? tracked = await _printersService.FindByIdForTemplateUpdateAsync(printer.Id, CancellationToken.None);
        tracked.Should().NotBeNull();

        // Simulate user editing the printer name
        tracked!.Name = "Updated By User";
        tracked.MultiMaterial = true;

        // Simulate a background service updating the same row via a separate scope
        // (changes RowVersion in the database, making our tracked entity stale)
        await using (AsyncServiceScope bgScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext bgDb = bgScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Printer? bgPrinter = await bgDb.Printers.FirstOrDefaultAsync(p => p.Id == printer.Id);
            bgPrinter.Should().NotBeNull();
            bgPrinter!.Notes = "Background status update";
            await bgDb.SaveChangesAsync();
        }

        // Act: SaveChangesWithRetryAsync should handle the stale RowVersion
        Func<Task> act = () => _printersService.SaveChangesWithRetryAsync(CancellationToken.None);
        await act.Should().NotThrowAsync<DbUpdateConcurrencyException>();

        // Assert: user's changes persisted despite the concurrent modification
        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        AppDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Printer? saved = await verifyDb.Printers.AsNoTracking().FirstOrDefaultAsync(p => p.Id == printer.Id);
        saved.Should().NotBeNull();
        saved!.Name.Should().Be("Updated By User");
        saved.MultiMaterial.Should().BeTrue();
        // Background service's change should also be present (merged via OriginalValues refresh)
        saved.Notes.Should().Be("Background status update");
    }

    [Fact]
    public async Task SaveChangesWithRetryAsync_ConcurrentApiKeyRotation_KeepsRotationAndDecryptedEntity()
    {
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "Secret Retry Printer",
            ServerUrl = "http://192.168.1.51",
            BackendPort = 7125,
            ApiKey = "original-key",
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Printer tracked = (await _printersService.FindByIdForTemplateUpdateAsync(printer.Id, CancellationToken.None))!;
        tracked.ApiKey.Should().Be("original-key");
        tracked.Name = "Renamed By User";

        await using (AsyncServiceScope bgScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext bgDb = bgScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Printer bgPrinter = await bgDb.Printers.SingleAsync(p => p.Id == printer.Id);
            bgPrinter.ApiKey = "rotated-key";
            await bgDb.SaveChangesAsync();
        }

        await _printersService.SaveChangesWithRetryAsync(CancellationToken.None);

        tracked.ApiKey.Should().Be("rotated-key", "the retried entity keeps secrets decrypted like a repository load");
        tracked.Credential!.ApiKey.Should().Be("rotated-key", "backend calls must not authenticate with the pre-rotation key");
        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        Printer saved = await verifyScope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id);
        saved.Name.Should().Be("Renamed By User");
        saved.ApiKey.Should().StartWith("CfDJ");
        verifyScope.ServiceProvider.GetRequiredService<ISensitiveDataProtector>().Unprotect(saved.ApiKey)
            .Should().Be("rotated-key", "an unchanged secret must not overwrite a concurrent rotation");
    }

    [Fact]
    public async Task SaveChangesWithRetryAsync_UnreadableStoredApiKey_LeavesSecretUntouched()
    {
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "Unreadable Secret Printer",
            ServerUrl = "http://192.168.1.52",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();

        Printer tracked = (await _printersService.FindByIdForTemplateUpdateAsync(printer.Id, CancellationToken.None))!;
        tracked.Name = "Renamed With Unreadable Key";

        // A concurrent writer stores ciphertext from another key ring: it looks protected but
        // cannot be decrypted here, so re-encrypting it on retry would rewrite an untouched secret.
        string unreadable = "CfDJ8" + new string('A', 120);
        await using (AsyncServiceScope bgScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext bgDb = bgScope.ServiceProvider.GetRequiredService<AppDbContext>();
            await bgDb.Printers.Where(p => p.Id == printer.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(p => p.ApiKey, unreadable)
                    .SetProperty(p => p.Notes, "Background status update")
                    .SetProperty(p => p.Revision, p => p.Revision + 1));
        }

        await _printersService.SaveChangesWithRetryAsync(CancellationToken.None);

        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        Printer saved = await verifyScope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id);
        saved.Name.Should().Be("Renamed With Unreadable Key");
        saved.Notes.Should().Be("Background status update");
        saved.ApiKey.Should().Be(unreadable, "a retry must not rewrite a secret the caller never touched");
    }

    [Fact]
    public async Task SaveChangesWithRetryAsync_CallerModifiedLegacyPlaintext_EncryptsSecret()
    {
        // Behaviour guard, not a reproduction: today the interceptor encrypts the caller-modified
        // secret in place before the conflict, so this passes even without the callerModified skip.
        // It pins the outcome in case encryption ordering changes (issue #4426).
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "Legacy Secret Printer",
            ServerUrl = "http://192.168.1.53",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();
        _dbContext.ChangeTracker.Clear();
        await _dbContext.Printers.Where(p => p.Id == printer.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.ApiKey, "legacy-key"));

        Printer tracked = (await _printersService.FindByIdForTemplateUpdateAsync(printer.Id, CancellationToken.None))!;
        tracked.Name = "Resaved Legacy Key";
        tracked.ApiKey = "legacy-key";
        _dbContext.Entry(tracked).Property(p => p.ApiKey).IsModified = true;

        await using (AsyncServiceScope bgScope = _factory.Services.CreateAsyncScope())
        {
            await bgScope.ServiceProvider.GetRequiredService<AppDbContext>().Printers.Where(p => p.Id == printer.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(p => p.Revision, p => p.Revision + 1));
        }

        await _printersService.SaveChangesWithRetryAsync(CancellationToken.None);

        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        Printer saved = await verifyScope.ServiceProvider.GetRequiredService<AppDbContext>()
            .Printers.AsNoTracking().SingleAsync(p => p.Id == printer.Id);
        saved.Name.Should().Be("Resaved Legacy Key");
        saved.ApiKey.Should().StartWith("CfDJ", "a secret the caller modified is encrypted even if it equals the stored value");
        verifyScope.ServiceProvider.GetRequiredService<ISensitiveDataProtector>().Unprotect(saved.ApiKey)
            .Should().Be("legacy-key");
    }

    [Fact]
    public async Task SaveChangesWithRetryAsync_NoConflict_SavesNormally()
    {
        // Arrange
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "No Conflict Printer",
            ServerUrl = "http://192.168.1.51",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();

        // Load and modify
        Printer? tracked = await _printersService.FindByIdForTemplateUpdateAsync(printer.Id, CancellationToken.None);
        tracked.Should().NotBeNull();
        tracked!.Name = "Simply Updated";

        // Act: no concurrent modification — should save cleanly
        Func<Task> act = () => _printersService.SaveChangesWithRetryAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        // Assert
        await using AsyncServiceScope verifyScope = _factory.Services.CreateAsyncScope();
        AppDbContext verifyDb = verifyScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Printer? saved = await verifyDb.Printers.AsNoTracking().FirstOrDefaultAsync(p => p.Id == printer.Id);
        saved!.Name.Should().Be("Simply Updated");
    }

    [Fact]
    public async Task SaveChangesWithRetryAsync_EntityDeleted_ThrowsException()
    {
        // Arrange
        (Guid mfgId, Guid modelId) = await SeedCatalogAsync();
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "Deleted Printer",
            ServerUrl = "http://192.168.1.52",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = mfgId,
            ModelId = modelId
        };
        _dbContext.Printers.Add(printer);
        await _dbContext.SaveChangesAsync();

        // Load with tracking
        Printer? tracked = await _printersService.FindByIdForTemplateUpdateAsync(printer.Id, CancellationToken.None);
        tracked.Should().NotBeNull();
        tracked!.Name = "Will fail";

        // Delete the printer via a separate scope (simulates deletion by another process)
        await using (AsyncServiceScope bgScope = _factory.Services.CreateAsyncScope())
        {
            AppDbContext bgDb = bgScope.ServiceProvider.GetRequiredService<AppDbContext>();
            Printer? toDelete = await bgDb.Printers.FirstOrDefaultAsync(p => p.Id == printer.Id);
            bgDb.Printers.Remove(toDelete!);
            await bgDb.SaveChangesAsync();
        }

        // Act & Assert: should throw because the entity no longer exists
        Func<Task> act = () => _printersService.SaveChangesWithRetryAsync(CancellationToken.None);
        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }
}
