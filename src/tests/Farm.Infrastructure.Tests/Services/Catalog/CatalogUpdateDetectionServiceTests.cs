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
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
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

    [Fact]
    public async Task DetectAndHandleUpdatesAsync_AutoApplyEnabled_PersistsSyncWithoutDuplicateServiceStateRow()
    {
        // Regression coverage for a review finding on the #2228 fix: the AutoApply re-query
        // (which reloads each outdated printer WITH tracking, in its own per-printer service
        // scope) must also Include(ServiceState). PrintersService's real ApplyModelTemplateAsync
        // unconditionally calls an "EnsureServiceState" helper that creates a brand-new
        // PrinterServiceState when the navigation is null. If the re-query omits the Include,
        // that helper always sees null (every outdated printer already has a ServiceState row by
        // construction of the "outdated" filter) and creates a duplicate row colliding on the
        // PrinterId primary key — SaveChangesAsync then throws, is swallowed by the per-printer
        // catch block, and LastModelSyncAt silently never advances, reproducing the exact
        // "detection is dead" symptom of #2228 one level deeper, in the auto-apply path.
        (string dbName, Guid printerId, Guid userId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 100);

        var printersService = new Mock<IPrintersService>();
        printersService
            .Setup(s => s.ApplyModelTemplateAsync(It.IsAny<Printer>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Printer, bool, CancellationToken>((printer, _, _) =>
            {
                // Mirrors PrintersService.EnsureServiceState + the "always mark sync complete"
                // line in ApplyModelTemplateAsync: creates a ServiceState row from scratch when
                // the navigation was never loaded, exactly like the production helper does.
                printer.ServiceState ??= new PrinterServiceState { PrinterId = printer.Id };
                printer.ServiceState.LastModelSyncAt = DateTime.UtcNow;
            })
            .ReturnsAsync(true);

        CatalogUpdateDetectionService service = CreateService(
            dbName, userId, autoApply: true, out CatalogUpdateSettings settings, printersService.Object);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        await using AppDbContext db = OpenDbContext(dbName);

        (await db.PrinterServiceStates.AsNoTracking().CountAsync()).Should().Be(
            1, "the auto-apply re-query must Include(ServiceState) so the existing row is reused " +
               "instead of creating a duplicate that collides on the PrinterId primary key");

        PrinterServiceState? state = await db.PrinterServiceStates
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.PrinterId == printerId);
        state.Should().NotBeNull();
        state!.LastModelSyncAt.Should().NotBeNull().And.BeAfter(DateTime.UtcNow.AddMinutes(-1),
            "a successful auto-apply must persist the new sync timestamp — before the ServiceState " +
            "Include was added to the re-query, the duplicate-key failure was silently swallowed and " +
            "LastModelSyncAt never advanced from its stale seeded value");
    }

    [Fact]
    public async Task DetectAndHandleUpdatesAsync_AutoApplyReturnsFalse_StillPersistsSyncTimestamp()
    {
        // Regression coverage for a review finding on the #2228 fix: PrintersService's real
        // ApplyModelTemplateAsync unconditionally advances ServiceState.LastModelSyncAt — even
        // when it returns false because the printer already has every template value set —
        // specifically so HasCatalogUpdate clears once the sync is recorded (see its "Always
        // mark the sync as complete" comment). AutoApplyUpdatesAsync must persist that change
        // regardless of the mock/real service's boolean return value: gating SaveChangesAsync on
        // `applied` would leave LastModelSyncAt stale whenever no template fields needed
        // updating, so the printer would be re-detected as outdated on every subsequent scan —
        // reproducing the "detection never actually resolves" symptom of #2228 even after a
        // successful auto-apply pass.
        (string dbName, Guid printerId, Guid userId) = await SeedAsync(
            modelUpdatedAt: DateTime.UtcNow,
            lastModelSyncAt: DateTime.UtcNow.AddDays(-1),
            modelMaxBedTemp: 100);

        var printersService = new Mock<IPrintersService>();
        printersService
            .Setup(s => s.ApplyModelTemplateAsync(It.IsAny<Printer>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Callback<Printer, bool, CancellationToken>((printer, _, _) =>
            {
                // Mirrors the real ApplyModelTemplateAsync: it always advances the sync
                // timestamp on the tracked ServiceState even when no template field changed.
                printer.ServiceState ??= new PrinterServiceState { PrinterId = printer.Id };
                printer.ServiceState.LastModelSyncAt = DateTime.UtcNow;
            })
            .ReturnsAsync(false); // No template fields needed changing — production returns false here.

        CatalogUpdateDetectionService service = CreateService(
            dbName, userId, autoApply: true, out CatalogUpdateSettings settings, printersService.Object);

        await service.DetectAndHandleUpdatesAsync(settings, CancellationToken.None);

        await using AppDbContext db = OpenDbContext(dbName);
        PrinterServiceState? state = await db.PrinterServiceStates
            .AsNoTracking()
            .SingleOrDefaultAsync(s => s.PrinterId == printerId);
        state.Should().NotBeNull();
        state!.LastModelSyncAt.Should().NotBeNull().And.BeAfter(DateTime.UtcNow.AddMinutes(-1),
            "ApplyModelTemplateAsync returning false (no fields needed changing) must not prevent " +
            "the advanced sync timestamp from being saved — otherwise the printer would be " +
            "re-detected as outdated forever, even after auto-apply successfully ran");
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
        IPrintersService? printersService = null)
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
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton(usersRepository.Object);
        services.AddSingleton(printersService ?? Mock.Of<IPrintersService>());
        ServiceProvider provider = services.BuildServiceProvider();

        var settingsMonitor = new Mock<IOptionsMonitor<CatalogUpdateSettings>>();
        settingsMonitor.Setup(m => m.CurrentValue).Returns(settings);

        return new CatalogUpdateDetectionService(
            provider,
            NullLogger<CatalogUpdateDetectionService>.Instance,
            settingsMonitor.Object,
            Mock.Of<IBackgroundServiceMonitor>());
    }
}
