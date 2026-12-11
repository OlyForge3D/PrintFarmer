using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Auth;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Domain.Notifications;
using Farm.Infrastructure.Repositories.Users;
using Farm.Infrastructure.Services.Background;
using Farm.Infrastructure.Services.Catalog;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Farm.Infrastructure.Tests.Services.Printers;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.Catalog;

/// <summary>
/// Regression coverage for issue #2228: <see cref="CatalogUpdateDetectionService"/>'s
/// printer query used to load <c>Model</c> and <c>Toolheads</c> via <c>.Include()</c> but never
/// <c>ServiceState</c>, then filtered in-memory on <c>p.ServiceState != null</c>. Since
/// <c>ServiceState</c> was never included (and there is no lazy-loading proxy configured), it
/// was always <c>null</c>, so the "outdated printers" filter always produced zero matches and
/// catalog update detection silently never fired for any printer, ever. These tests exercise
/// <see cref="CatalogUpdateDetectionService.DetectAndHandleUpdatesAsync"/> (made <c>internal</c>
/// for this purpose) directly against a real EF Core query pipeline, proving detection actually
/// fires when a printer's model is genuinely newer than its last recorded sync.
///
/// <see cref="AppDbContext"/> is registered per-<see cref="IServiceScope"/> (not as a singleton)
/// so that each internal <c>CreateScope()</c> call inside the service under test — including the
/// dedicated per-printer scope used by the auto-apply path — resolves a genuinely fresh context
/// instance, exactly like production DI. Sharing a single context instance across those scopes
/// would let EF Core's relationship-fixup silently re-populate the <c>ServiceState</c> navigation
/// from already-tracked entities even when the real query is missing its <c>.Include()</c>,
/// masking the exact bug these tests exist to catch.
/// </summary>
public class CatalogUpdateDetectionServiceTests
{
    [Fact]
    public async Task DetectAndHandleUpdatesAsync_ModelUpdatedAfterLastSync_CreatesNotification()
    {
        // The printer's stored bed-temperature value differs from the current catalog value.
        (string dbName, _, Guid userId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 100);

        CatalogUpdateDetectionService service = CreateService(dbName, userId, autoApply: false, out CatalogUpdateSettings settings);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        await using AppDbContext db = OpenDbContext(dbName);
        List<Notification> notifications = await db.Notifications.ToListAsync();
        notifications.Should().ContainSingle(
            n => n.UserId == userId && n.Type == NotificationType.CatalogUpdateAvailable,
            "the printer's model was updated after its last recorded sync, so detection must " +
            "fire and notify active users — before the #2228 fix, ServiceState was never " +
            "Include()d so this filter always evaluated to false and no notification was ever created");
    }

    [Fact]
    public async Task DetectAndHandleUpdatesAsync_ModelSyncedAfterModelUpdate_CreatesNoNotification()
    {
        // A newer catalog revision must not create a notification when the printer already
        // stores the catalog values.
        (string dbName, _, _) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 100,
            printerMaxBedTemp: 100);

        CatalogUpdateDetectionService service = CreateService(dbName, Guid.NewGuid(), autoApply: false, out CatalogUpdateSettings settings);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        await using AppDbContext db = OpenDbContext(dbName);
        List<Notification> notifications = await db.Notifications.ToListAsync();
        notifications.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetectAndHandleUpdatesAsync_AutoApplyMissingValue_PersistsWithoutDuplicateServiceStateRow(bool existingState)
    {
        (string dbName, Guid printerId, Guid userId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 110,
            printerMaxBedTemp: null);
        if (!existingState)
        {
            await using AppDbContext seed = OpenDbContext(dbName);
            seed.PrinterServiceStates.Remove(await seed.PrinterServiceStates.SingleAsync());
            await seed.SaveChangesAsync();
        }

        CatalogUpdateDetectionService service = CreateService(dbName, userId, true, out CatalogUpdateSettings settings);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        await using AppDbContext db = OpenDbContext(dbName);
        (await db.PrinterServiceStates.CountAsync()).Should().Be(1);
        (await db.Printers.SingleAsync(p => p.Id == printerId)).MaxBedTemp.Should().Be(110);
        (await db.PrinterServiceStates.SingleAsync()).LastModelSyncAt.Should().BeAfter(DateTime.UtcNow.AddMinutes(-1));
        (await db.Notifications.CountAsync()).Should().Be(0, "a completed auto-fill has no remaining review to notify");
    }

    [Fact]
    public async Task DetectAndHandleUpdatesAsync_AutoApplyPreservesOverride_NotifiesAndKeepsWithoutRepeatedWrites()
    {
        (string database, Guid printerId, Guid userId) = await SeedAsync(
            DateTime.UtcNow, DateTime.UtcNow.AddDays(-1), modelMaxBedTemp: 110, printerMaxBedTemp: 90);
        await using (AppDbContext seed = OpenDbContext(database))
        {
            (await seed.Printers.SingleAsync()).MaxPrintSpeed = null;
            await seed.SaveChangesAsync();
        }
        var writes = new SavedEntriesInterceptor();
        CatalogUpdateDetectionService service = CreateService(database, userId, true, out CatalogUpdateSettings settings, writes);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        Printer first;
        string notificationId;
        await using (AppDbContext db = OpenDbContext(database))
        {
            first = await db.Printers.Include(p => p.Model).Include(p => p.ServiceState).SingleAsync();
            first.MaxBedTemp.Should().Be(90);
            first.MaxPrintSpeed.Should().Be(150);
            PrinterModelTemplateDiff.GetDifferences(first).Should().ContainSingle()
                .Which.Field.Should().Be("maxBedTemp");
            Notification notification = await db.Notifications.SingleAsync();
            notificationId = notification.Id;
            notification.IsRead.Should().BeFalse();
            notification.Metadata.Should().Contain(PrinterModelTemplateDiff.GetReviewFingerprint(first),
                "notification consent must describe the post-fill review, not the pre-fill snapshot");
        }
        int firstScanWrites = writes.SavedEntries;
        firstScanWrites.Should().BeGreaterThan(0);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        writes.SavedEntries.Should().Be(firstScanWrites, "unchanged pending overrides must not trigger writes on later scans");

        await using (AppDbContext db = OpenDbContext(database))
        {
            Printer printer = await db.Printers.Include(p => p.Model).Include(p => p.ServiceState).SingleAsync(p => p.Id == printerId);
            printer.Revision.Should().Be(first.Revision);
            printer.ServiceState!.LastModelSyncAt.Should().Be(first.ServiceState!.LastModelSyncAt);
            printer.ServiceState.LastCapabilityUpdate.Should().Be(first.ServiceState.LastCapabilityUpdate);
            (await db.Notifications.SingleAsync()).Id.Should().Be(notificationId);
            await PrintersServiceCatalogUpdateFlagTests.CreateService(db).ApplyModelTemplateReviewAsync(
                printer, [], ["maxBedTemp"], CancellationToken.None);
            await db.SaveChangesAsync();
        }

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        writes.SavedEntries.Should().Be(firstScanWrites);
        await using (AppDbContext db = OpenDbContext(database))
        {
            Printer printer = await db.Printers.Include(p => p.Model).Include(p => p.ServiceState).SingleAsync();
            printer.MaxBedTemp.Should().Be(90);
            PrinterModelTemplateDiff.GetDifferences(printer).Should().BeEmpty();
            (await db.Notifications.SingleAsync()).IsRead.Should().BeTrue();
            printer.Model!.MaxBedTemp = 120;
            await db.SaveChangesAsync();
        }

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        int newTemplateWrites = writes.SavedEntries;
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        writes.SavedEntries.Should().Be(newTemplateWrites);
        await using AppDbContext verify = OpenDbContext(database);
        (await verify.Printers.SingleAsync()).MaxBedTemp.Should().Be(90);
        (await verify.Notifications.CountAsync()).Should().Be(2);
        (await verify.Notifications.CountAsync(notification => !notification.IsRead)).Should().Be(1);
    }

    [Fact]
    public async Task DetectAndHandleUpdatesAsync_AutoApplyRespectsPersistedKeepOfMissingValue()
    {
        (string database, _, Guid userId) = await SeedAsync(
            DateTime.UtcNow, DateTime.UtcNow.AddDays(-1), modelMaxBedTemp: 110, printerMaxBedTemp: null);
        Printer kept;
        await using (AppDbContext db = OpenDbContext(database))
        {
            kept = await db.Printers.Include(p => p.Model).Include(p => p.ServiceState).SingleAsync();
            await PrintersServiceCatalogUpdateFlagTests.CreateService(db).ApplyModelTemplateReviewAsync(
                kept, [], ["maxBedTemp"], CancellationToken.None);
            await db.SaveChangesAsync();
        }
        var writes = new SavedEntriesInterceptor();
        CatalogUpdateDetectionService service = CreateService(database, userId, true, out CatalogUpdateSettings settings, writes);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        writes.SavedEntries.Should().Be(0);
        await using AppDbContext verify = OpenDbContext(database);
        Printer printer = await verify.Printers.Include(p => p.ServiceState).SingleAsync();
        printer.MaxBedTemp.Should().BeNull();
        printer.Revision.Should().Be(kept.Revision);
        printer.ServiceState!.LastModelSyncAt.Should().Be(kept.ServiceState!.LastModelSyncAt);
        (await verify.Notifications.CountAsync()).Should().Be(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DetectAndHandleUpdatesAsync_ResolvedReviewThenNewTemplate_RetiresOldAlertAndNotifiesAgain(bool keep)
    {
        (string database, Guid printerId, Guid userId) = await SeedAsync(
            DateTime.UtcNow, DateTime.UtcNow.AddDays(-1), modelMaxBedTemp: 100);
        CatalogUpdateDetectionService service = CreateService(database, userId, false, out CatalogUpdateSettings settings);
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await using (AppDbContext db = OpenDbContext(database))
        {
            (await db.Notifications.CountAsync()).Should().Be(1, "an unchanged review must not create duplicate unread alerts");
            Printer printer = await db.Printers.Include(p => p.ServiceState).SingleAsync(p => p.Id == printerId);
            if (keep)
            {
                printer.ServiceState!.CatalogUpdateKeptValuesJson = "{\"maxBedTemp\":\"100\"}";
            }
            else
            {
                printer.MaxBedTemp = 100;
            }

            await db.SaveChangesAsync();
        }

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await using (AppDbContext db = OpenDbContext(database))
        {
            (await db.Notifications.SingleAsync()).IsRead.Should().BeTrue();
            PrinterModel model = await db.PrinterModels.SingleAsync();
            model.MaxBedTemp = 110;
            await db.SaveChangesAsync();
        }

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await using AppDbContext verify = OpenDbContext(database);
        List<Notification> alerts = await verify.Notifications.OrderBy(n => n.CreatedAt).ToListAsync();
        alerts.Should().HaveCount(2);
        alerts[0].IsRead.Should().BeTrue();
        alerts[1].IsRead.Should().BeFalse();
        alerts[1].Metadata.Should().NotBe(alerts[0].Metadata);
        alerts[1].Body.Should().Contain("accept or keep");
    }

    [Fact]
    public async Task DetectAndHandleUpdatesAsync_UnreadOlderTemplate_ReplacesAlertForNewDifferences()
    {
        (string database, _, Guid userId) = await SeedAsync(
            DateTime.UtcNow, DateTime.UtcNow.AddDays(-1), modelMaxBedTemp: 100);
        CatalogUpdateDetectionService service = CreateService(database, userId, false, out CatalogUpdateSettings settings);
        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await using (AppDbContext db = OpenDbContext(database))
        {
            (await db.PrinterModels.SingleAsync()).MaxBedTemp = 110;
            await db.SaveChangesAsync();
        }

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);
        await using AppDbContext verify = OpenDbContext(database);
        (await verify.Notifications.CountAsync()).Should().Be(2);
        (await verify.Notifications.CountAsync(n => !n.IsRead)).Should().Be(1);
    }

    private static async Task<(string DbName, Guid PrinterId, Guid UserId)> SeedAsync(
        DateTime modelUpdatedAt,
        DateTime? lastModelSyncAt,
        int? modelMaxBedTemp = 120,
        int? printerMaxBedTemp = 120)
    {
        string dbName = $"CatalogUpdateDetectionServiceTests_{Guid.NewGuid():N}";

        Guid modelId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Guid userId = Guid.NewGuid();

        await using AppDbContext db = OpenDbContext(dbName);

        db.PrinterModels.Add(new PrinterModel
        {
            Id = modelId,
            Name = "Test model",
            UpdatedAt = modelUpdatedAt,
            MaxBedTemp = modelMaxBedTemp,
            MaxPrintSpeed = 150,
        });

        db.Printers.Add(new Printer
        {
            Id = printerId,
            Name = "Catalog detection test printer",
            Backend = (int)PrinterBackend.Moonraker,
            ModelId = modelId,
            ServerUrl = "http://catalog-detection-test.local",
            IsEnabled = true,
            MaxBedTemp = printerMaxBedTemp,
            MaxPrintSpeed = 150,
        });

        db.PrinterServiceStates.Add(new PrinterServiceState
        {
            PrinterId = printerId,
            LastModelSyncAt = lastModelSyncAt
        });

        await db.SaveChangesAsync();
        return (dbName, printerId, userId);
    }

    private static AppDbContext OpenDbContext(string dbName)
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        return new AppDbContext(options);
    }

    private static CatalogUpdateDetectionService CreateService(
        string dbName,
        Guid userId,
        bool autoApply,
        out CatalogUpdateSettings settings,
        SaveChangesInterceptor? interceptor = null)
    {
        settings = new CatalogUpdateSettings { Enabled = true, AutoApply = autoApply };

        var usersRepository = new Mock<IUsersRepository>();
        usersRepository
            .Setup(r => r.GetUsersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<UserDto>)new List<UserDto>
            {
                new() { Id = userId, Username = "active-user", IsActive = true }
            });

        var services = new ServiceCollection();

        // Scoped (the AddDbContext default), backed by the same named InMemory database, so
        // every IServiceScope created inside the service under test — including the dedicated
        // per-printer scopes in the auto-apply path — gets its own fresh AppDbContext instance
        // that must rely on explicit .Include() calls, just like production.
        services.AddDbContext<AppDbContext>(o =>
        {
            o.UseInMemoryDatabase(dbName);
            if (interceptor is not null)
            {
                o.AddInterceptors(interceptor);
            }
        });
        services.AddSingleton(usersRepository.Object);
        services.AddScoped<IPrintersService>(scope =>
            PrintersServiceCatalogUpdateFlagTests.CreateService(scope.GetRequiredService<AppDbContext>()));
        ServiceProvider provider = services.BuildServiceProvider();

        var settingsMonitor = new Mock<IOptionsMonitor<CatalogUpdateSettings>>();
        settingsMonitor.Setup(m => m.CurrentValue).Returns(settings);

        return new CatalogUpdateDetectionService(
            provider,
            NullLogger<CatalogUpdateDetectionService>.Instance,
            settingsMonitor.Object,
            Mock.Of<IBackgroundServiceMonitor>());
    }

    private sealed class SavedEntriesInterceptor : SaveChangesInterceptor
    {
        public int SavedEntries { get; private set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            SavedEntries += result;
            return ValueTask.FromResult(result);
        }
    }
}
