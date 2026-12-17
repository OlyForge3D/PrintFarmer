using System.Data.Common;
using System.Net;
using System.Text.Json;
using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Security;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Production-path tests for <c>PrintersService.SetToolheadSpoolAsync</c> covering the
/// Bishop/Hicks/Vasquez review blocks B3 (legacy single-tool T0 binds via the Printer scalar,
/// never a fabricated MMU gate at index 0) and B6 (a durable <see cref="FilamentSwapOverride"/>
/// audit row is written in the SAME unit of work as the binding, and only for a genuine
/// authorized override). Uses a real <see cref="AppUnitOfWork"/> over a SQLite in-memory
/// database so the audit row actually persists (relational SaveChanges wraps binding + audit in
/// a single transaction) rather than being asserted against a fake.
/// </summary>
public sealed class PrintersServiceSwapBindingTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly DbContextOptions<AppDbContext> _options;

    public PrintersServiceSwapBindingTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        TestSqlitePragmaEnforcer.EnsureForeignKeysEnabled(_connection);
        _options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        using AppDbContext db = new(_options);
        db.Database.EnsureCreated();
    }

    public void Dispose() => _connection.Dispose();

    private AppDbContext NewDb() => new(_options);

    private static PrintersService CreateService(
        AppDbContext db,
        Mock<ISpoolmanService> spoolman,
        IFilamentCoverageBroadcaster? coverageBroadcaster = null,
        IFilamentCoverageSpoolResolver? spoolResolver = null,
        IBackendClientFactory? backendClientFactory = null,
        SpoolBindingMutationGate? bindingGate = null,
        IConfiguration? configuration = null)
    {
        backendClientFactory ??= Mock.Of<IBackendClientFactory>();
        spoolResolver ??= CreateResolver(spoolman);
        var uow = new AppUnitOfWork(db, Mock.Of<ISensitiveDataProtector>());
        return new PrintersService(
            uow,
            db,
            backendClientFactory,
            Mock.Of<IBackendCapabilityFactory>(),
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            Mock.Of<IPrinterStatusClientFactory>(),
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<ISensitiveDataProtector>(),
            spoolman.Object,
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<Farm.Infrastructure.Services.StorageManagement.IStoragePathService>(),
            spoolResolver,
            coverageBroadcaster,
            configuration: configuration,
            spoolBindingMutationGate: bindingGate);
    }

    [Theory]
    [InlineData(7, false, false, false)]
    [InlineData(8, false, false, false)]
    [InlineData(7, true, false, false)]
    [InlineData(8, true, false, false)]
    [InlineData(7, false, true, false)]
    [InlineData(7, true, true, false)]
    [InlineData(7, false, true, true)]
    [InlineData(7, true, true, true)]
    public async Task RebindOverlapsDelete_DoesNotResurrectDeletedSpoolOrLoseReplacementMetadata(
        int newSpoolId, bool legacyBind, bool deleteFirst, bool switchSource)
    {
        Guid printerId = SeedPrinterWithExistingToolhead(
            currentSpoolId: newSpoolId == 7 ? 6 : 7, currentMaterial: "PLA", backend: PrinterBackend.PrusaLink);
        var bindingGate = new SpoolBindingMutationGate();
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spoolman = new Mock<ISpoolmanService>();
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = "http://spoolman.local" };
        spoolman.Setup(s => s.GetConfig()).Returns(() => new SpoolmanConfigDto(config["Spoolman:BaseUrl"]!));
        spoolman.Setup(s => s.GetSpoolByIdAsync(newSpoolId, It.IsAny<CancellationToken>()))
            .Returns(async (int _, CancellationToken ct) =>
            {
                lookupStarted.SetResult();
                await releaseLookup.Task.WaitAsync(ct);
                return new SpoolmanSpoolDto(newSpoolId, "Replacement spool", "PLA", 500, "#111111", true);
            });
        var settings = new Mock<ISettingsService>();
        var spoolmanSettings = new SpoolmanSettings { BaseUrl = "http://spoolman.local" };
        settings.Setup(s => s.Get<SpoolmanSettings>()).Returns(spoolmanSettings);
        settings.Setup(s => s.GetSectionSnapshot(SpoolmanSettings.SectionName)).Returns(
            new SettingsSectionSnapshot(spoolmanSettings, SettingsSectionSnapshot.AbsentRowVersion));
        using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connection))
            .AddSingleton(settings.Object)
            .BuildServiceProvider();
        var cleaner = new DeletedSpoolReferenceCleaner(provider.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<DeletedSpoolReferenceCleaner>.Instance);
        var releaseDelete = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var handler = new ConfirmedDeleteHandler(deleteFirst ? releaseDelete.Task : Task.CompletedTask);
        using var http = new HttpClient(handler);
        var remote = new SpoolmanService(http, settings.Object, NullLogger<SpoolmanService>.Instance,
            AppDbTestHelpers.PermissiveEgressGuard(), cleaner, bindingGate);
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken ct = testTimeout.Token;
        await using AppDbContext db = NewDb();
        long configurationRevision = await db.Printers.AsNoTracking().Where(p => p.Id == printerId)
            .Select(p => p.ConfigurationRevision).SingleAsync(ct);
        PrintersService service = CreateService(db, spoolman, bindingGate: bindingGate, configuration: config);

        Task? delete = deleteFirst ? remote.DeleteSpoolFromSpoolmanAsync(7, ct) : null;
        if (switchSource)
        {
            config["Spoolman:BaseUrl"] = "http://replacement-spoolman.local";
        }

        Task<CommandResult> bind = legacyBind
            ? service.SetActiveSpoolAsync(printerId, newSpoolId, ct)
            : service.SetToolheadSpoolAsync(printerId, 0, newSpoolId, ct);

        if (deleteFirst)
        {
            try
            {
                Assert.True(handler.Requested);
                Assert.False(lookupStarted.Task.IsCompleted);
            }
            finally
            {
                releaseLookup.TrySetResult();
                releaseDelete.TrySetResult();
            }
        }
        else
        {
            try
            {
                await lookupStarted.Task.WaitAsync(ct);
                delete = remote.DeleteSpoolFromSpoolmanAsync(7, ct);
                if (newSpoolId == 7)
                {
                    Assert.False(handler.Requested);
                }
                else
                {
                    await delete;
                }
            }
            finally
            {
                releaseLookup.TrySetResult();
            }
        }

        Assert.Equal(!deleteFirst || switchSource, (await bind).Success);
        await (delete ?? throw new InvalidOperationException("The delete operation was not started"));
        await using AppDbContext verify = NewDb();
        Printer persisted = await verify.Printers.Include(p => p.Toolheads).SingleAsync(p => p.Id == printerId, ct);
        Toolhead toolhead = Assert.Single(persisted.Toolheads);
        if (switchSource)
        {
            Assert.Equal(7, toolhead.CurrentSpoolId);
            Assert.Equal("PLA", toolhead.CurrentMaterial);
            Assert.Equal("#111111", toolhead.CurrentFilamentColor);
        }
        else if (deleteFirst)
        {
            Assert.Equal(6, toolhead.CurrentSpoolId);
            Assert.Equal("PLA", toolhead.CurrentMaterial);
            Assert.Equal("#111111", toolhead.CurrentFilamentColor);
        }
        else if (newSpoolId == 7)
        {
            Assert.Null(toolhead.CurrentSpoolId);
            Assert.Null(toolhead.CurrentMaterial);
            Assert.Null(toolhead.CurrentFilamentColor);
        }
        else
        {
            Assert.Equal(8, toolhead.CurrentSpoolId);
            Assert.Equal("PLA", toolhead.CurrentMaterial);
            Assert.Equal("#111111", toolhead.CurrentFilamentColor);
        }

        Assert.Equal(configurationRevision, persisted.ConfigurationRevision);
    }

    private sealed class ConfirmedDeleteHandler(Task release) : HttpMessageHandler
    {
        public bool Requested { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = true;
            await release.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebind_WhenCentralSourceChangesDuringLookup_RejectsOldSource(bool legacyBind)
    {
        Guid printerId = SeedPrinterWithExistingToolhead(6, "PLA", PrinterBackend.PrusaLink);
        var gate = new SpoolBindingMutationGate();
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = "http://old.local" };
        var lookupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLookup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<ISpoolmanService> oldSource = Spoolman(7, "PLA");
        oldSource.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://old.local"));
        oldSource.Setup(s => s.GetSpoolByIdAsync(7, It.IsAny<CancellationToken>()))
            .Returns(async (int _, CancellationToken ct) =>
            {
                lookupStarted.SetResult();
                await releaseLookup.Task.WaitAsync(ct);
                return new SpoolmanSpoolDto(7, "Old spool", "PLA", 500, "#111111", true);
            });
        Mock<ISpoolmanService> newSource = Spoolman(7, "PETG");
        newSource.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://replacement.local"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;
        await using AppDbContext dbA = NewDb();
        await using AppDbContext dbB = NewDb();
        PrintersService a = CreateService(dbA, oldSource, bindingGate: gate, configuration: config);
        PrintersService b = CreateService(dbB, newSource, bindingGate: gate, configuration: config);
        Task<CommandResult> bindA = legacyBind ? a.SetActiveSpoolAsync(printerId, 7, token) : a.SetToolheadSpoolAsync(printerId, 0, 7, token);
        await lookupStarted.Task.WaitAsync(token);
        config["Spoolman:BaseUrl"] = "http://replacement.local";
        Task<CommandResult> bindB = legacyBind ? b.SetActiveSpoolAsync(printerId, 7, token) : b.SetToolheadSpoolAsync(printerId, 0, 7, token);
        releaseLookup.SetResult();

        Assert.False((await bindA).Success);
        Assert.True((await bindB).Success);
        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId, token);
        Assert.Equal((7, "PETG", "#ABCDEF"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(true, 7)]
    [InlineData(false, 8)]
    [InlineData(true, 8)]
    public async Task Rebind_WhenSourceChangesAfterValidation_RollsBackOldSourceWrite(bool legacyBind, int replacementId)
    {
        Guid printerId = SeedPrinterWithExistingToolhead(6, "PLA", PrinterBackend.PrusaLink);
        var gate = new SpoolBindingMutationGate();
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = "http://old.local" };
        Mock<ISpoolmanService> oldSource = Spoolman(7, "PLA");
        oldSource.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://old.local"));
        Mock<ISpoolmanService> replacement = Spoolman(replacementId, "PETG");
        replacement.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://replacement.local"));
        await using AppDbContext dbB = NewDb();
        PrintersService b = CreateService(dbB, replacement, bindingGate: gate, configuration: config);
        Task<CommandResult>? bindB = null;
        var beforeWrite = new BeforeBindingTransaction(async ct =>
        {
            config["Spoolman:BaseUrl"] = "http://replacement.local";
            bindB = b.SetToolheadSpoolAsync(printerId, 0, replacementId, ct);
            if (replacementId == 7)
            {
                Assert.False(bindB.IsCompleted);
            }
            else
            {
                Assert.True((await bindB).Success);
            }
        });
        await using AppDbContext dbA = new(new DbContextOptionsBuilder<AppDbContext>(_options).AddInterceptors(beforeWrite).Options);
        PrintersService a = CreateService(dbA, oldSource, bindingGate: gate, configuration: config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;

        CommandResult oldResult = legacyBind ? await a.SetActiveSpoolAsync(printerId, 7, token)
            : await a.SetToolheadSpoolAsync(printerId, 0, 7, token);

        Assert.False(oldResult.Success);
        Assert.True((await (bindB ?? throw new InvalidOperationException("The replacement bind did not start"))).Success);
        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId, token);
        Assert.Equal((replacementId, "PETG", "#ABCDEF"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebind_BackendChangesBeforeWrite_CannotPersistAfterRemoteDeletion(bool legacyBind)
    {
        const string url = "http://spoolman.local";
        Guid printerId = SeedPrinterWithExistingToolhead(6, "PLA", PrinterBackend.Moonraker);
        var gate = new SpoolBindingMutationGate();
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = url };
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.Get<SpoolmanSettings>()).Returns(new SpoolmanSettings { BaseUrl = url });
        using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connection))
            .BuildServiceProvider();
        var cleaner = new DeletedSpoolReferenceCleaner(provider.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<DeletedSpoolReferenceCleaner>.Instance);
        using var handler = new ConfirmedDeleteHandler(Task.CompletedTask);
        using var http = new HttpClient(handler);
        var remote = new SpoolmanService(http, settings.Object, NullLogger<SpoolmanService>.Instance,
            AppDbTestHelpers.PermissiveEgressGuard(), cleaner, gate);
        Task? deletion = null;
        var beforeWrite = new BeforeBindingTransaction(async ct =>
        {
            await using AppDbContext db = NewDb();
            Printer printer = await db.Printers.SingleAsync(p => p.Id == printerId, ct);
            printer.Backend = (int)PrinterBackend.PrusaLink;
            await db.SaveChangesAsync(ct);
            deletion = remote.DeleteSpoolFromSpoolmanAsync(7, ct);
            Assert.False(handler.Requested);
        });
        await using AppDbContext bindDb = new(new DbContextOptionsBuilder<AppDbContext>(_options).AddInterceptors(beforeWrite).Options);
        PrintersService binder = CreateService(bindDb, Spoolman(7, "PETG"), bindingGate: gate, configuration: config);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        CancellationToken token = timeout.Token;

        CommandResult bind = legacyBind ? await binder.SetActiveSpoolAsync(printerId, 7, token)
            : await binder.SetToolheadSpoolAsync(printerId, 0, 7, token);
        Assert.False(bind.Success);
        await (deletion ?? throw new InvalidOperationException("The delete did not start"));
        Assert.True(handler.Requested);
        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId, token);
        Assert.Equal((6, "PLA", "#111111"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
    }

    [Fact]
    public async Task Rebind_SameCentralNumericIdWithNewMetadata_RefreshesBindingAndDoesNotDuplicateAudit()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(6, "PLA", PrinterBackend.PrusaLink);
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = "http://replacement.local" };
        Mock<ISpoolmanService> spoolman = Spoolman(7, "PETG");
        spoolman.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://replacement.local"));
        await using AppDbContext db = NewDb();
        PrintersService service = CreateService(db, spoolman, bindingGate: new SpoolBindingMutationGate(), configuration: config);
        var audit = new FilamentSwapOverrideContext("operator-id", "Operator", "Use PETG", "PLA", "PETG", []);

        Assert.True((await service.SetToolheadSpoolAsync(printerId, 0, 7, audit, SpoolBindPolicy.Guided, CancellationToken.None)).Success);
        spoolman.Setup(s => s.GetSpoolByIdAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(7, "spool-7", "PETG", 500, "#123456", true));
        Assert.True((await service.SetToolheadSpoolAsync(printerId, 0, 7, audit, SpoolBindPolicy.Guided, CancellationToken.None)).Success);

        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId);
        Assert.Equal((7, "PETG", "#123456"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
        Assert.Single(await verify.Set<FilamentSwapOverride>().ToListAsync());
    }

    [Fact]
    public async Task Rebind_SameCentralNumericIdWithNewMaterial_WritesOverrideAudit()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(7, "PLA", PrinterBackend.PrusaLink);
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = "http://replacement.local" };
        Mock<ISpoolmanService> spoolman = Spoolman(7, "PETG");
        spoolman.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://replacement.local"));
        await using AppDbContext db = NewDb();
        PrintersService service = CreateService(db, spoolman, bindingGate: new SpoolBindingMutationGate(), configuration: config);
        var audit = new FilamentSwapOverrideContext("operator-id", "Operator", "Use PETG", "PLA", "PETG", []);

        Assert.True((await service.SetToolheadSpoolAsync(printerId, 0, 7, audit, SpoolBindPolicy.Guided, CancellationToken.None)).Success);

        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId);
        Assert.Equal((7, "PETG"), (persisted.CurrentSpoolId, persisted.CurrentMaterial));
        Assert.Single(await verify.Set<FilamentSwapOverride>().ToListAsync());
    }

    [Fact]
    public async Task Rebind_SameCentralNumericIdSameMaterialDistinctOverride_WritesOverrideAudit()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(7, "PLA", PrinterBackend.PrusaLink);
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = "http://replacement.local" };
        Mock<ISpoolmanService> spoolman = Spoolman(7, "PLA");
        spoolman.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://replacement.local"));
        await using AppDbContext db = NewDb();
        PrintersService service = CreateService(db, spoolman, bindingGate: new SpoolBindingMutationGate(), configuration: config);
        var audit = new FilamentSwapOverrideContext("operator-id", "Operator", "Run PETG job on PLA", "PETG", "PLA", []);

        Assert.True((await service.SetToolheadSpoolAsync(printerId, 0, 7, audit, SpoolBindPolicy.Guided, CancellationToken.None)).Success);

        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId);
        Assert.Equal((7, "PLA", "#ABCDEF"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
        FilamentSwapOverride written = Assert.Single(await verify.Set<FilamentSwapOverride>().ToListAsync());
        Assert.Equal("PETG", written.ExpectedMaterial);
    }

    private sealed class BeforeBindingTransaction(Func<CancellationToken, Task> beforeWrite) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await beforeWrite(cancellationToken);
            return result;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rebind_MoonrakerBinding_DoesNotReadCentralMutationSource(bool legacyBind)
    {
        Guid printerId = SeedPrinterWithExistingToolhead(6, "PLA", PrinterBackend.Moonraker);
        Mock<ISpoolmanService> spoolman = Spoolman(7, "PETG");
        spoolman.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("file:///unusable"));
        await using AppDbContext db = NewDb();
        PrintersService service = CreateService(db, spoolman, bindingGate: new SpoolBindingMutationGate());

        CommandResult result = legacyBind
            ? await service.SetActiveSpoolAsync(printerId, 7, CancellationToken.None)
            : await service.SetToolheadSpoolAsync(printerId, 0, 7, CancellationToken.None);

        Assert.True(result.Success);
        spoolman.Verify(s => s.GetConfig(), Times.Never);
        await using AppDbContext verify = NewDb();
        Assert.Equal(7, await verify.Toolheads.Where(t => t.PrinterId == printerId).Select(t => t.CurrentSpoolId).SingleAsync());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Rebind_QueuedBehindCleanup_PreservesNamespaceAndDoesNotRecreateDeletedReference(bool legacyBind, bool reload)
    {
        const string oldUrl = "http://old.local";
        const string replacementUrl = "http://replacement.local";
        Guid printerId = SeedPrinterWithExistingToolhead(7, "PLA", PrinterBackend.PrusaLink);
        using var config = new ConfigurationManager { ["Spoolman:BaseUrl"] = oldUrl };
        var gate = new SpoolBindingMutationGate();
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interceptor = new BeforeCleanupWrite(cleanupStarted, releaseCleanup);
        using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connection).AddInterceptors(interceptor))
            .BuildServiceProvider();
        var cleaner = new DeletedSpoolReferenceCleaner(provider.GetRequiredService<IServiceScopeFactory>(), config,
            NullLogger<DeletedSpoolReferenceCleaner>.Instance);
        using var recovery = new DeletedSpoolCleanupRecovery(cleaner, gate, NullLogger<DeletedSpoolCleanupRecovery>.Instance);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken token = timeout.Token;
        Mock<ISpoolmanService> spoolman = Spoolman(7, "PETG");
        spoolman.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto(reload ? replacementUrl : oldUrl));
        await using AppDbContext db = NewDb();
        PrintersService service = CreateService(db, spoolman, bindingGate: gate, configuration: config);
        recovery.Enqueue(oldUrl, 7);
        await recovery.StartAsync(token);
        try
        {
            await cleanupStarted.Task.WaitAsync(token);
            if (reload)
            {
                config["Spoolman:BaseUrl"] = replacementUrl;
            }

            Task<CommandResult> bind = legacyBind
                ? service.SetActiveSpoolAsync(printerId, 7, token)
                : service.SetToolheadSpoolAsync(printerId, 0, 7, token);
            Assert.False(bind.IsCompleted);
            releaseCleanup.SetResult();
            Assert.Equal(reload, (await bind).Success);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await recovery.StopAsync(token);
        }

        await using AppDbContext verify = NewDb();
        Toolhead persisted = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId, token);
        Assert.Equal(reload ? ((int?)7, "PETG", "#ABCDEF") : (null, null, null),
            (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
    }

    private sealed class BeforeCleanupWrite(TaskCompletionSource cleanupStarted, TaskCompletionSource releaseCleanup) : DbCommandInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                cleanupStarted.TrySetResult();
                await releaseCleanup.Task.WaitAsync(cancellationToken);
            }

            return result;
        }
    }

    private static IFilamentCoverageSpoolResolver CreateResolver(Mock<ISpoolmanService> spoolman)
    {
        var resolver = new Mock<IFilamentCoverageSpoolResolver>();
        resolver.Setup(r => r.ResolveSpoolAsync(
                It.IsAny<Printer>(),
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .Returns(async (Printer _, int spoolId, CancellationToken ct) =>
            {
                SpoolmanSpoolDto? spool = await spoolman.Object.GetSpoolByIdAsync(spoolId, ct);
                return new FilamentCoverageSpoolSnapshot(
                    spool,
                    TracksLiveConsumption: false,
                    spool is null ? FilamentCoverageSpoolResolver.ReasonSpoolNotFound : null);
            });
        return resolver.Object;
    }

    private static Mock<ISpoolmanService> Spoolman(int spoolId, string material)
    {
        var spoolman = new Mock<ISpoolmanService>();
        spoolman.Setup(s => s.GetSpoolByIdAsync(spoolId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(spoolId, $"spool-{spoolId}", material, 500, "#ABCDEF", true));
        return spoolman;
    }

    private Guid SeedLegacyPrinterNoToolheads()
    {
        using AppDbContext db = NewDb();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Test Manufacturer" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Test Model", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "legacy",
            ServerUrl = "http://legacy.local",
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
        };
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.SaveChanges();
        return printer.Id;
    }

    private Guid SeedMmuPrinterNoToolheads()
    {
        using AppDbContext db = NewDb();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "MMU Manufacturer" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "MMU Model", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "mmu",
            ServerUrl = "http://mmu.local",
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            HasMmu = true,
        };
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.SaveChanges();
        return printer.Id;
    }

    private Guid SeedPrinterWithExistingToolhead(
        int? currentSpoolId = null,
        string? currentMaterial = null,
        PrinterBackend backend = PrinterBackend.Moonraker)
    {
        using AppDbContext db = NewDb();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Toolhead Manufacturer" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Toolhead Model", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = "toolhead",
            ServerUrl = "http://toolhead.local",
            Backend = (int)backend,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
        };
        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Index = 0,
            Name = "T0",
            IsPrimary = true,
            CurrentSpoolId = currentSpoolId,
            CurrentMaterial = currentMaterial,
            CurrentFilamentColor = "#111111",
        });
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.SaveChanges();
        return printer.Id;
    }

    private void SeedRelevantJob(Guid printerId, string? requiredMaterial)
    {
        using AppDbContext db = NewDb();
        db.PrintJobs.Add(new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "relevant-job",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Printing,
            RequiredMaterialType = requiredMaterial,
            QueuePosition = 1,
            QueuedAt = DateTime.UtcNow,
        });
        db.SaveChanges();
    }

    // ── B3: legacy single-tool T0 materializes its physical primary toolhead ──

    [Fact]
    public async Task SetToolheadSpoolAsync_LegacyT0NoRow_MaterializesPhysicalPrimary_NoGateCreated()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(77, "PLA");

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 77, CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        // B3: the spool lives on the physical primary toolhead — never a fabricated MMU gate.
        Toolhead primary = saved.Toolheads.Should().ContainSingle().Subject;
        primary.Index.Should().Be(0);
        primary.IsPrimary.Should().BeTrue();
        primary.ToolheadType.Should().Be(ToolheadType.Physical);
        primary.CurrentSpoolId.Should().Be(77);
        primary.CurrentMaterial.Should().Be("PLA");
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    // ── Defence-in-depth: spoolId 0 means "release", never "bind spool 0" ──

    [Fact]
    public async Task SetToolheadSpoolAsync_NonPositiveSpoolId_RejectedWithoutPersisting()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(77, "PLA");

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 0, CancellationToken.None);
            result.Success.Should().BeFalse();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.Toolheads.Should().BeEmpty("a rejected non-positive spoolId must never persist as a bogus binding");
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    // ── B6: durable override audit written atomically with the binding ──

    [Fact]
    public async Task SetToolheadSpoolAsync_WithOverrideContext_WritesDurableAudit_AtomicallyWithBinding()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(88, "PETG");
        Guid affectedJob = Guid.NewGuid();
        var ctx = new FilamentSwapOverrideContext(
            UserId: "user-42",
            UserName: "op",
            Reason: "operator override",
            ExpectedMaterial: "PLA",
            ScannedMaterial: "PETG",
            AffectedJobIds: new[] { affectedJob });

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 88, ctx, SpoolBindPolicy.Guided, CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.Toolheads.Should().ContainSingle(t => t.Index == 0).Which.CurrentSpoolId.Should().Be(88);

        FilamentSwapOverride audit = await verify.FilamentSwapOverrides.SingleAsync();
        audit.PrinterId.Should().Be(printerId);
        audit.ToolheadIndex.Should().Be(0);
        audit.SpoolId.Should().Be(88);
        audit.UserId.Should().Be("user-42");
        audit.UserName.Should().Be("op");
        audit.Reason.Should().Be("operator override");
        audit.ExpectedMaterial.Should().Be("PLA");
        audit.ScannedMaterial.Should().Be("PETG");
        audit.CreatedAtUtc.Should().BeAfter(DateTime.UtcNow.AddMinutes(-5));
        JsonSerializer.Deserialize<List<Guid>>(audit.AffectedJobIdsJson)
            .Should().ContainSingle().Which.Should().Be(affectedJob);
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_WithoutOverrideContext_WritesNoAudit()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(5, "PLA");

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            await service.SetToolheadSpoolAsync(printerId, 0, 5, overrideAudit: null, SpoolBindPolicy.Guided, CancellationToken.None);
        }

        await using AppDbContext verify = NewDb();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_WhenBindFails_WritesNoAudit()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        // Spoolman lookup throws → the bind fails before staging/committing anything, so the
        // audit row must NOT be written (no success-shaped fallback, atomic rollback).
        var spoolman = new Mock<ISpoolmanService>();
        spoolman.Setup(s => s.GetSpoolByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("spoolman down"));

        var ctx = new FilamentSwapOverrideContext("u", "n", "reason", "PLA", "PETG", Array.Empty<Guid>());

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 99, ctx, SpoolBindPolicy.Guided, CancellationToken.None);
            result.Success.Should().BeFalse();
        }

        await using AppDbContext verify = NewDb();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.Toolheads.Should().BeEmpty();
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_OutOfRangeIndex_ReturnsFailure_NoAudit()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        var spoolman = new Mock<ISpoolmanService>(MockBehavior.Strict);
        var ctx = new FilamentSwapOverrideContext("u", "n", "reason", "PLA", "PETG", Array.Empty<Guid>());

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 99, 1, ctx, SpoolBindPolicy.Guided, CancellationToken.None);
            result.Success.Should().BeFalse();
        }

        await using AppDbContext verify = NewDb();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    // ── C1: guided bind fails closed when the commit-time spool re-resolution is null ──

    [Fact]
    public async Task SetToolheadSpoolAsync_GuidedLegacyT0_CommitTimeSpoolNull_PersistsNothing()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = SpoolmanReturningNull();
        var ctx = new FilamentSwapOverrideContext("u", "n", "reason", "PLA", "PETG", Array.Empty<Guid>());

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId, 0, 77, ctx, SpoolBindPolicy.Guided, CancellationToken.None);
            result.Success.Should().BeFalse();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.CurrentMaterial.Should().BeNull();
        saved.Toolheads.Should().BeEmpty();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_DirectLegacyT0_CommitTimeSpoolNull_StillAssigns()
    {
        // Converged non-change: the generic/legacy DIRECT control keeps its assign-anyway
        // behavior even when the spool no longer resolves (material simply stays null).
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = SpoolmanReturningNull();

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 77, CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        Toolhead primary = saved.Toolheads.Should().ContainSingle(t => t.Index == 0).Subject;
        primary.CurrentSpoolId.Should().Be(77);
        primary.CurrentMaterial.Should().BeNull();
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_DirectMoonrakerBinding_RetainsCentralLookupSemantics()
    {
        Guid printerId = SeedPrinterWithExistingToolhead();
        Mock<ISpoolmanService> central = Spoolman(77, "CENTRAL");
        var sourceResolver = new Mock<IFilamentCoverageSpoolResolver>(MockBehavior.Strict);

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(
                db,
                central,
                spoolResolver: sourceResolver.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                77,
                CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentMaterial.Should().Be("CENTRAL");
        sourceResolver.VerifyNoOtherCalls();
        central.Verify(
            s => s.GetSpoolByIdAsync(77, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── C3: gate materialization + bind + audit commit in ONE SaveChanges ──

    [Fact]
    public async Task SetToolheadSpoolAsync_GuidedMmuGate_CommitTimeSpoolNull_NoGate_NoPromotion_NoAudit()
    {
        // A valid unmaterialized MMU gate would promote MultiMaterial and stage gate rows.
        // Under guided mode a null commit-time re-resolution must leave nothing tracked or
        // persisted (C1 + C3).
        Guid printerId = SeedMmuPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = SpoolmanReturningNull();
        var ctx = new FilamentSwapOverrideContext("u", "n", "reason", "PLA", "PETG", Array.Empty<Guid>());

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId, 1, 88, ctx, SpoolBindPolicy.Guided, CancellationToken.None);
            result.Success.Should().BeFalse();

            // The request-scoped context may be saved again by later work. Failed binding must
            // leave no tracked promotion/gates/audit that such a save could accidentally commit.
            await db.SaveChangesAsync();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.Toolheads.Should().BeEmpty();
        saved.MultiMaterial.Should().BeFalse();
        (await verify.Toolheads.CountAsync()).Should().Be(0);
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_GuidedMmuGate_Success_CommitsGateBindAndAudit_Atomically()
    {
        Guid printerId = SeedMmuPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(88, "PETG");
        Guid affectedJob = Guid.NewGuid();
        var ctx = new FilamentSwapOverrideContext(
            "user-9", "op", "override", "PLA", "PETG", new[] { affectedJob });

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId, 1, 88, ctx, SpoolBindPolicy.Guided, CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.MultiMaterial.Should().BeTrue();

        Toolhead gate = saved.Toolheads.Single(t => t.Index == 1);
        gate.CurrentSpoolId.Should().Be(88);
        gate.CurrentMaterial.Should().Be("PETG");

        FilamentSwapOverride audit = await verify.FilamentSwapOverrides.SingleAsync();
        audit.ToolheadIndex.Should().Be(1);
        audit.SpoolId.Should().Be(88);
        audit.UserId.Should().Be("user-9");
    }

    [Fact]
    public async Task GuidedLegacyT0_ValidatorOkThenCommitLookupNull_PersistsNothing()
    {
        Guid printerId = SeedLegacyPrinterNoToolheads();
        SeedRelevantJob(printerId, "PLA");
        Mock<ISpoolmanService> spoolman = SpoolmanSequence(88, "PLA", second: null);

        await using (AppDbContext db = NewDb())
        {
            IFilamentCoverageSpoolResolver resolver = CreateResolver(spoolman);
            var validator = new PrinterToolheadSwapValidator(
                db,
                resolver);
            SwapValidationResult validation = await validator.ValidateAsync(
                printerId, 0, 88, CancellationToken.None);
            validation.Result!.Status.Should().Be(SwapValidationStatus.Ok);

            PrintersService service = CreateService(db, spoolman, spoolResolver: resolver);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                overrideAudit: null,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        spoolman.Verify(
            s => s.GetSpoolByIdAsync(88, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).SingleAsync(p => p.Id == printerId);
        saved.CurrentMaterial.Should().BeNull();
        saved.Toolheads.Should().BeEmpty();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task GuidedExistingToolhead_ValidatorMismatchThenCommitLookupNull_PreservesBindingAndNoAudit()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(currentSpoolId: 12, currentMaterial: "ABS");
        SeedRelevantJob(printerId, "PLA");
        Mock<ISpoolmanService> spoolman = SpoolmanSequence(88, "PETG", second: null);

        await using (AppDbContext db = NewDb())
        {
            IFilamentCoverageSpoolResolver resolver = CreateResolver(spoolman);
            var validator = new PrinterToolheadSwapValidator(
                db,
                resolver);
            SwapValidationResult validation = await validator.ValidateAsync(
                printerId, 0, 88, CancellationToken.None);
            SwapValidationResultDto body = validation.Result!;
            body.Status.Should().Be(SwapValidationStatus.Mismatch);

            var audit = new FilamentSwapOverrideContext(
                "user-1",
                "operator",
                "approved mismatch",
                body.Expected,
                body.Scanned,
                body.AffectedJobs.Select(j => j.JobId).ToArray());
            PrintersService service = CreateService(db, spoolman, spoolResolver: resolver);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                audit,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        spoolman.Verify(
            s => s.GetSpoolByIdAsync(88, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentSpoolId.Should().Be(12);
        saved.CurrentMaterial.Should().Be("ABS");
        saved.CurrentFilamentColor.Should().Be("#111111");
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task GuidedUnmaterializedMmuGate_ValidatorOkThenCommitLookupNull_NoTopologyPersists()
    {
        Guid printerId = SeedMmuPrinterNoToolheads();
        SeedRelevantJob(printerId, "PLA");
        Mock<ISpoolmanService> spoolman = SpoolmanSequence(88, "PLA", second: null);

        await using (AppDbContext db = NewDb())
        {
            IFilamentCoverageSpoolResolver resolver = CreateResolver(spoolman);
            var validator = new PrinterToolheadSwapValidator(
                db,
                resolver);
            SwapValidationResult validation = await validator.ValidateAsync(
                printerId, 1, 88, CancellationToken.None);
            validation.Result!.Status.Should().Be(SwapValidationStatus.Ok);

            PrintersService service = CreateService(db, spoolman, spoolResolver: resolver);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                1,
                88,
                overrideAudit: null,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        spoolman.Verify(
            s => s.GetSpoolByIdAsync(88, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).SingleAsync(p => p.Id == printerId);
        saved.MultiMaterial.Should().BeFalse();
        saved.Toolheads.Should().BeEmpty();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task GuidedUnmaterializedMmuGate_CommitLookupThrows_NoTrackedTopologyCanPersist()
    {
        Guid printerId = SeedMmuPrinterNoToolheads();
        var spoolman = new Mock<ISpoolmanService>();
        spoolman.Setup(s => s.GetSpoolByIdAsync(88, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("spoolman unavailable"));

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                1,
                88,
                overrideAudit: null,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).SingleAsync(p => p.Id == printerId);
        saved.MultiMaterial.Should().BeFalse();
        saved.Toolheads.Should().BeEmpty();
    }

    [Fact]
    public async Task GuidedUnmaterializedMmuGate_FinalSaveFails_NoTrackedChangesCanPersistLater()
    {
        Guid printerId = SeedMmuPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(88, "PETG");
        var interceptor = new ThrowOnceSaveChangesInterceptor();
        DbContextOptions<AppDbContext> failingOptions = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors(interceptor)
            .Options;
        var audit = new FilamentSwapOverrideContext(
            "user-1",
            "operator",
            "approved mismatch",
            "PLA",
            "PETG",
            Array.Empty<Guid>());

        await using (var db = new AppDbContext(failingOptions))
        {
            PrintersService service = CreateService(db, spoolman);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                1,
                88,
                audit,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();

            // The interceptor throws only once. A later request-scope save must have nothing
            // from the failed bind left to commit.
            await db.SaveChangesAsync();
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).SingleAsync(p => p.Id == printerId);
        saved.MultiMaterial.Should().BeFalse();
        saved.Toolheads.Should().BeEmpty();
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
    }

    [Fact]
    public void ToolheadModel_HasUniqueCanonicalPrinterIndex()
    {
        using AppDbContext db = NewDb();
        Microsoft.EntityFrameworkCore.Metadata.IEntityType toolheadEntity = db.Model
            .FindEntityType(typeof(Toolhead))!;
        Microsoft.EntityFrameworkCore.Metadata.IIndex index = toolheadEntity
            .GetIndexes()
            .Single(i => i.Properties.Select(p => p.Name)
                .SequenceEqual(new[] { nameof(Toolhead.PrinterId), nameof(Toolhead.Index) }));

        index.IsUnique.Should().BeTrue();
        index.GetDatabaseName().Should().Be("UX_Toolheads_PrinterId_Index");

        // Referencing FKs are allowed only for the F6 (issue #711) additions. All use Restrict
        // to avoid SQL Server multiple-cascade-path violations. Physical toolheads have no
        // standalone deletion path, and MMU gates are not eligible for maintenance scope.
        HashSet<string> allowedReferencingTypes =
        [
            nameof(Farm.Infrastructure.Domain.FilamentFallbackGroupMember),
            nameof(Farm.Infrastructure.Domain.MaintenanceAlert),
            nameof(Farm.Infrastructure.Domain.MaintenanceLog),
            nameof(Farm.Infrastructure.Domain.PrinterMaintenanceSchedule),
        ];
        List<Microsoft.EntityFrameworkCore.Metadata.IForeignKey> referencingForeignKeys = toolheadEntity
            .GetReferencingForeignKeys()
            .ToList();
        IEnumerable<string> actualReferencingTypes = referencingForeignKeys
            .Select(fk => fk.DeclaringEntityType.ClrType.Name);
        actualReferencingTypes.Should().BeSubsetOf(allowedReferencingTypes);
        referencingForeignKeys.Should().OnlyContain(fk => fk.DeleteBehavior == DeleteBehavior.Restrict);
    }

    [Fact]
    public async Task GuidedConcurrentFirstGateBinds_OneSucceeds_OneConflicts_AndTopologyRemainsCanonical()
    {
        string databasePath = Path.Join(
            AppContext.BaseDirectory,
            $"toolhead-race-{Guid.NewGuid():N}.db");
        string connectionString = $"Data Source={databasePath};Default Timeout=30";

        try
        {
            await using var anchor = new SqliteConnection(connectionString);
            await anchor.OpenAsync();
            await using (SqliteCommand command = anchor.CreateCommand())
            {
                command.CommandText = "PRAGMA journal_mode=WAL; PRAGMA busy_timeout=30000;";
                _ = await command.ExecuteNonQueryAsync();
            }

            DbContextOptions<AppDbContext> seedOptions = new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connectionString)
                .Options;
            Guid printerId;
            await using (var seed = new AppDbContext(seedOptions))
            {
                await seed.Database.EnsureCreatedAsync();
                var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Race Manufacturer" };
                var model = new PrinterModel
                {
                    Id = Guid.NewGuid(),
                    Name = "Race Model",
                    ManufacturerId = manufacturer.Id,
                };
                var printer = new Printer
                {
                    Id = Guid.NewGuid(),
                    Name = "race-printer",
                    ServerUrl = "http://race.local",
                    Backend = (int)PrinterBackend.Moonraker,
                    ManufacturerId = manufacturer.Id,
                    ModelId = model.Id,
                    HasMmu = true,
                };
                printerId = printer.Id;
                seed.AddRange(manufacturer, model, printer);
                await seed.SaveChangesAsync();
            }

            using var barrier = new Barrier(2);
            Mock<ISpoolmanService> central = new(MockBehavior.Strict);
            var resolver = new Mock<IFilamentCoverageSpoolResolver>();
            resolver.Setup(r => r.ResolveSpoolAsync(
                    It.IsAny<Printer>(),
                    88,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new FilamentCoverageSpoolSnapshot(
                    new SpoolmanSpoolDto(88, "race", "PETG", 500, "#ABCDEF", true),
                    TracksLiveConsumption: true,
                    ErrorReason: null));

            async Task<CommandResult> BindAsync(string userId)
            {
                var interceptor = new CoordinatedFirstSaveInterceptor(barrier);
                DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite(connectionString)
                    .AddInterceptors(interceptor)
                    .Options;
                await using var db = new AppDbContext(options);
                PrintersService service = CreateService(
                    db,
                    central,
                    spoolResolver: resolver.Object);
                var audit = new FilamentSwapOverrideContext(
                    userId,
                    userId,
                    "concurrent override",
                    "PLA",
                    "PETG",
                    Array.Empty<Guid>());
                CommandResult result = await service.SetToolheadSpoolAsync(
                    printerId,
                    1,
                    88,
                    audit,
                    SpoolBindPolicy.Guided,
                    CancellationToken.None);
                return result;
            }

            // IDISP013 false positive: both tasks are awaited via Task.WhenAll on the next
            // line, before this scope's disposables leave scope.
#pragma warning disable IDISP013 // Await in using
            Task<CommandResult> first = Task.Run(() => BindAsync("user-a"));
            Task<CommandResult> second = Task.Run(() => BindAsync("user-b"));
#pragma warning restore IDISP013
            CommandResult[] results = await Task.WhenAll(first, second);

            results.Count(r => r.Success).Should().Be(1);
            ToolheadSpoolBindResult conflict = results
                .OfType<ToolheadSpoolBindResult>()
                .Single(r => r.FailureKind == ToolheadSpoolBindFailureKind.TopologyConflict);
            conflict.Success.Should().BeFalse();

            await using var verify = new AppDbContext(seedOptions);
            Printer saved = await verify.Printers
                .Include(p => p.Toolheads)
                .SingleAsync(p => p.Id == printerId);
            saved.MultiMaterial.Should().BeTrue();
            saved.Toolheads.Should().HaveCount(4);
            saved.Toolheads.GroupBy(t => t.Index).Should().OnlyContain(g => g.Count() == 1);
            Toolhead gate = saved.Toolheads.Single(t => t.Index == 1);
            gate.CurrentSpoolId.Should().Be(88);
            gate.CurrentMaterial.Should().Be("PETG");
            (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(1);
        }
        finally
        {
            // Scope the pool clear to this test's own connection string instead of
            // calling the process-wide ClearAllPools(), which would disrupt other
            // tests' pooled SQLite connections running concurrently now that this
            // assembly is no longer fully serialized.
            using (var pooledConnection = new SqliteConnection(connectionString))
            {
                SqliteConnection.ClearPool(pooledConnection);
            }

            if (File.Exists(databasePath))
            {
                File.Delete(databasePath);
            }

            if (File.Exists($"{databasePath}-wal"))
            {
                File.Delete($"{databasePath}-wal");
            }

            if (File.Exists($"{databasePath}-shm"))
            {
                File.Delete($"{databasePath}-shm");
            }
        }
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_CoverageBroadcastFailsAfterCommit_ReturnsSuccess()
    {
        Guid printerId = SeedPrinterWithExistingToolhead();
        Mock<ISpoolmanService> spoolman = Spoolman(88, "PLA");
        var broadcaster = new Mock<IFilamentCoverageBroadcaster>();
        broadcaster.Setup(b => b.BroadcastPrinterChangedAsync(
                printerId,
                FilamentCoverageChangeReasons.SpoolBinding,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("signalr unavailable"));

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman, broadcaster.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                overrideAudit: null,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentSpoolId.Should().Be(88);
        saved.CurrentMaterial.Should().Be("PLA");
    }

    [Fact]
    public async Task GuidedNativePrinter_DuplicateCentralId_ValidatesBindsAndAuditsNativeMaterial()
    {
        Guid printerId = SeedPrinterWithExistingToolhead();
        SeedRelevantJob(printerId, "PLA");
        Mock<IBackendClient> native = new();
        native.As<ISupportsSpoolman>()
            .SetupSequence(n => n.GetSpoolmanSpoolsAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonSerializer.Serialize(
                new[] { new { id = 88, material = "PETG", remaining_weight = 400 } }))
            .ReturnsAsync(JsonSerializer.Serialize(
                new[] { new { id = 88, material = "ABS", remaining_weight = 400 } }));
        Mock<IBackendClientFactory> backendFactory = new();
        backendFactory.Setup(f => f.GetClient((int)PrinterBackend.Moonraker)).Returns(native.Object);
        Mock<ISpoolmanService> central = new(MockBehavior.Strict);
        var resolver = new FilamentCoverageSpoolResolver(
            central.Object,
            backendFactory.Object,
            NullLogger<FilamentCoverageSpoolResolver>.Instance);

        await using (AppDbContext db = NewDb())
        {
            var validator = new PrinterToolheadSwapValidator(db, resolver);
            SwapValidationResult validation = await validator.ValidateAsync(
                printerId,
                0,
                88,
                CancellationToken.None);
            SwapValidationResultDto body = validation.Result!;
            body.Status.Should().Be(SwapValidationStatus.Mismatch);
            body.Expected.Should().Be("PLA");
            body.Scanned.Should().Be("PETG");

            var audit = new FilamentSwapOverrideContext(
                "native-user",
                "operator",
                "native material override",
                body.Expected,
                body.Scanned,
                body.AffectedJobs.Select(j => j.JobId).ToArray());
            PrintersService service = CreateService(
                db,
                central,
                spoolResolver: resolver,
                backendClientFactory: backendFactory.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                audit,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentSpoolId.Should().Be(88);
        saved.CurrentMaterial.Should().Be("ABS");
        FilamentSwapOverride persistedAudit = await verify.FilamentSwapOverrides.SingleAsync();
        persistedAudit.ExpectedMaterial.Should().Be("PLA");
        persistedAudit.ScannedMaterial.Should().Be("ABS");
        native.As<ISupportsSpoolman>().Verify(
            n => n.GetSpoolmanSpoolsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        central.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GuidedManagedPrinter_DuplicateNativeId_UsesCentralMaterialForValidationAndBinding()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(backend: PrinterBackend.OctoPrint);
        SeedRelevantJob(printerId, "PLA");
        Mock<ISpoolmanService> central = new();
        central.Setup(s => s.GetConfig()).Returns(new SpoolmanConfigDto("http://central.local"));
        central.Setup(s => s.ListSpoolsAsync(
                It.IsAny<SpoolmanSpoolQueryParams>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(SpoolmanReadResult.Ok<SpoolmanSpoolDto>(
                [new SpoolmanSpoolDto(88, "central", "PLA", 400, "#FFFFFF", true)],
                1));
        Mock<IBackendClientFactory> backendFactory = new(MockBehavior.Strict);
        var resolver = new FilamentCoverageSpoolResolver(
            central.Object,
            backendFactory.Object,
            NullLogger<FilamentCoverageSpoolResolver>.Instance);

        await using (AppDbContext db = NewDb())
        {
            var validator = new PrinterToolheadSwapValidator(db, resolver);
            SwapValidationResult validation = await validator.ValidateAsync(
                printerId,
                0,
                88,
                CancellationToken.None);
            validation.Result!.Status.Should().Be(SwapValidationStatus.Ok);
            validation.Result.Scanned.Should().Be("PLA");

            PrintersService service = CreateService(
                db,
                central,
                spoolResolver: resolver,
                backendClientFactory: backendFactory.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                overrideAudit: null,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeTrue();
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentMaterial.Should().Be("PLA");
        central.Verify(
            s => s.ListSpoolsAsync(It.IsAny<SpoolmanSpoolQueryParams>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        central.Verify(
            s => s.GetSpoolByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
        backendFactory.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GuidedNativePrinter_CommitResolutionMissing_DoesNotSwitchToCentralOrWriteAudit()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(currentSpoolId: 12, currentMaterial: "ABS");
        SeedRelevantJob(printerId, "PLA");
        Mock<IBackendClient> native = new();
        native.As<ISupportsSpoolman>()
            .SetupSequence(n => n.GetSpoolmanSpoolsAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(JsonSerializer.Serialize(new[] { new { id = 88, material = "PETG" } }))
            .ReturnsAsync("[]");
        Mock<IBackendClientFactory> backendFactory = new();
        backendFactory.Setup(f => f.GetClient((int)PrinterBackend.Moonraker)).Returns(native.Object);
        Mock<ISpoolmanService> central = new(MockBehavior.Strict);
        var resolver = new FilamentCoverageSpoolResolver(
            central.Object,
            backendFactory.Object,
            NullLogger<FilamentCoverageSpoolResolver>.Instance);

        await using (AppDbContext db = NewDb())
        {
            var validator = new PrinterToolheadSwapValidator(db, resolver);
            SwapValidationResultDto body = (await validator.ValidateAsync(
                printerId,
                0,
                88,
                CancellationToken.None)).Result!;
            body.Status.Should().Be(SwapValidationStatus.Mismatch);
            body.Scanned.Should().Be("PETG");

            var audit = new FilamentSwapOverrideContext(
                "native-user",
                "operator",
                "override",
                body.Expected,
                body.Scanned,
                body.AffectedJobs.Select(j => j.JobId).ToArray());
            PrintersService service = CreateService(
                db,
                central,
                spoolResolver: resolver,
                backendClientFactory: backendFactory.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                audit,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentSpoolId.Should().Be(12);
        saved.CurrentMaterial.Should().Be("ABS");
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
        central.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GuidedNativePrinter_SourceUnavailable_IsUnknownAndCannotBindOrAudit()
    {
        Guid printerId = SeedPrinterWithExistingToolhead(currentSpoolId: 12, currentMaterial: "ABS");
        SeedRelevantJob(printerId, "PLA");
        Mock<IBackendClient> native = NativeClient(null);
        Mock<IBackendClientFactory> backendFactory = new();
        backendFactory.Setup(f => f.GetClient((int)PrinterBackend.Moonraker)).Returns(native.Object);
        Mock<ISpoolmanService> central = new(MockBehavior.Strict);
        var resolver = new FilamentCoverageSpoolResolver(
            central.Object,
            backendFactory.Object,
            NullLogger<FilamentCoverageSpoolResolver>.Instance);

        await using (AppDbContext db = NewDb())
        {
            var validator = new PrinterToolheadSwapValidator(db, resolver);
            SwapValidationResult validation = await validator.ValidateAsync(
                printerId,
                0,
                88,
                CancellationToken.None);
            validation.Result!.Status.Should().Be(SwapValidationStatus.Unknown);

            var audit = new FilamentSwapOverrideContext(
                "native-user",
                "operator",
                "must not persist",
                "PLA",
                "PETG",
                Array.Empty<Guid>());
            PrintersService service = CreateService(
                db,
                central,
                spoolResolver: resolver,
                backendClientFactory: backendFactory.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(
                printerId,
                0,
                88,
                audit,
                SpoolBindPolicy.Guided,
                CancellationToken.None);
            result.Success.Should().BeFalse();
            await db.SaveChangesAsync();
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentSpoolId.Should().Be(12);
        saved.CurrentMaterial.Should().Be("ABS");
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0);
        central.VerifyNoOtherCalls();
    }

    // ── H-3: spool-bind natural idempotency backstop (no-op re-bind) ──

    [Fact]
    public async Task SetToolheadSpoolAsync_RebindSameSpoolToMaterializedToolhead_IsIdempotentNoOp()
    {
        // Hicks H-3: re-binding the SAME spool to the SAME materialized (printer, toolhead)
        // slot must be a no-op — no coverage broadcast, no UpdatedAt churn, no audit — so a
        // replayed bind (Idempotency-Key retry while the replay flag is off/transitioning,
        // or a staleness-reclaimed retry) cannot produce duplicate state. This is
        // spool-bind's natural idempotency backstop, mirroring adjust and harvest.
        Guid printerId = SeedPrinterWithExistingToolhead(currentSpoolId: 77, currentMaterial: "PLA");

        DateTime seededUpdatedAt;
        await using (AppDbContext pre = NewDb())
        {
            Toolhead seeded = await pre.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
            seededUpdatedAt = seeded.UpdatedAt;
        }

        Mock<ISpoolmanService> spoolman = Spoolman(77, "PLA");
        var broadcaster = new Mock<IFilamentCoverageBroadcaster>();

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman, broadcaster.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 77, CancellationToken.None);
            result.Success.Should().BeTrue("re-binding the same spool to the same slot is a successful no-op");
        }

        await using AppDbContext verify = NewDb();
        Toolhead saved = await verify.Toolheads.SingleAsync(t => t.PrinterId == printerId && t.Index == 0);
        saved.CurrentSpoolId.Should().Be(77);
        saved.CurrentMaterial.Should().Be("PLA");
        saved.UpdatedAt.Should().Be(seededUpdatedAt, "a no-op re-bind must not churn UpdatedAt");
        (await verify.FilamentSwapOverrides.CountAsync()).Should().Be(0, "a no-op re-bind must not write an audit row");
        broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a no-op re-bind must not broadcast a coverage change");
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_RebindSameSpoolToLegacyT0_IsIdempotentNoOp()
    {
        // Hicks H-3: the legacy single-tool T0 path (materialized primary toolhead) gets the
        // same natural idempotency backstop — a re-bind of the already-bound spool is a no-op
        // that neither fabricates another toolhead row nor broadcasts a coverage change.
        Guid printerId = SeedLegacyPrinterNoToolheads();
        Mock<ISpoolmanService> spoolman = Spoolman(77, "PLA");

        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman);
            (await service.SetToolheadSpoolAsync(printerId, 0, 77, CancellationToken.None)).Success.Should().BeTrue();
        }

        var broadcaster = new Mock<IFilamentCoverageBroadcaster>();
        await using (AppDbContext db = NewDb())
        {
            PrintersService service = CreateService(db, spoolman, broadcaster.Object);
            CommandResult result = await service.SetToolheadSpoolAsync(printerId, 0, 77, CancellationToken.None);
            result.Success.Should().BeTrue("re-binding the same spool via the legacy T0 toolhead is a successful no-op");
        }

        await using AppDbContext verify = NewDb();
        Printer saved = await verify.Printers.Include(p => p.Toolheads).FirstAsync(p => p.Id == printerId);
        saved.Toolheads.Should().ContainSingle("a no-op re-bind must not fabricate another toolhead row")
            .Which.CurrentSpoolId.Should().Be(77);
        broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a no-op re-bind must not broadcast a coverage change");
    }

    private static Mock<ISpoolmanService> SpoolmanReturningNull()
    {
        var spoolman = new Mock<ISpoolmanService>();
        spoolman.Setup(s => s.GetSpoolByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SpoolmanSpoolDto?)null);
        return spoolman;
    }

    private static Mock<ISpoolmanService> SpoolmanSequence(
        int spoolId,
        string firstMaterial,
        SpoolmanSpoolDto? second)
    {
        var spoolman = new Mock<ISpoolmanService>();
        spoolman.SetupSequence(s => s.GetSpoolByIdAsync(spoolId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(
                spoolId,
                $"spool-{spoolId}",
                firstMaterial,
                500,
                "#ABCDEF",
                true))
            .ReturnsAsync(second);
        return spoolman;
    }

    private static Mock<IBackendClient> NativeClient(string? json)
    {
        Mock<IBackendClient> client = new();
        client.As<ISupportsSpoolman>()
            .Setup(n => n.GetSpoolmanSpoolsAsync(
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(json);
        return client;
    }

    private sealed class ThrowOnceSaveChangesInterceptor : SaveChangesInterceptor
    {
        private bool _shouldThrow = true;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_shouldThrow)
            {
                _shouldThrow = false;
                throw new InvalidOperationException("simulated relational save failure");
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class CoordinatedFirstSaveInterceptor(Barrier barrier) : SaveChangesInterceptor
    {
        private int _coordinated;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _coordinated, 1) == 0)
            {
                if (!barrier.SignalAndWait(TimeSpan.FromSeconds(30), cancellationToken))
                {
                    throw new TimeoutException("Concurrent gate-save barrier timed out.");
                }
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }
}
