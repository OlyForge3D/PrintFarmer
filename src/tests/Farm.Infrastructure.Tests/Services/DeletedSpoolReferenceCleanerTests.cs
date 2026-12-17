using System.Data.Common;
using System.Net;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services;

public sealed class DeletedSpoolReferenceCleanerTests : IDisposable
{
    private const string CentralUrl = "http://spoolman.local";
    private readonly SqliteConnection _connection = AppDbTestHelpers.CreateOpenSqliteConnection();
    private readonly ServiceProvider _provider;
    private readonly Mock<IFilamentCoverageBroadcaster> _broadcaster = new();
    private readonly BeforeToolheadUpdate _beforeUpdate = new();
    private readonly ConfigurationManager _configuration = new() { ["Spoolman:BaseUrl"] = CentralUrl };

    public DeletedSpoolReferenceCleanerTests()
    {
        AppDbTestHelpers.CreateContext(_connection, ensureCreated: true).Dispose();
        _provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connection).AddInterceptors(_beforeUpdate))
            .BuildServiceProvider();
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_CentralBinding_ClearsSpoolMaterialAndColorAndBroadcasts()
    {
        (Guid printerId, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync("HTTP://SPOOLMAN.local/", 7, CancellationToken.None);

        Assert.Equal(1, cleared);
        Toolhead toolhead = await ReadToolheadAsync(toolheadId);
        Assert.Null(toolhead.CurrentSpoolId);
        Assert.Null(toolhead.CurrentMaterial);
        Assert.Null(toolhead.CurrentFilamentColor);
        _broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(printerId, FilamentCoverageChangeReasons.SpoolBinding, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_OtherSpoolAndMoonrakerNamespace_AreUntouched()
    {
        (_, Guid otherSpoolToolhead) = Seed(PrinterBackend.PrusaLink, spoolId: 8);
        (_, Guid moonrakerToolhead) = Seed(PrinterBackend.Moonraker, spoolId: 7);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None);

        Assert.Equal(0, cleared);
        Assert.Equal(8, (await ReadToolheadAsync(otherSpoolToolhead)).CurrentSpoolId);
        Toolhead moonraker = await ReadToolheadAsync(moonrakerToolhead);
        Assert.Equal(7, moonraker.CurrentSpoolId);
        Assert.Equal("PLA", moonraker.CurrentMaterial);
        _broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_WhenCandidatesChange_PreservesRebindAndNativeNamespace()
    {
        (_, Guid reboundId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);
        (Guid switchedPrinterId, Guid nativeId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);
        (Guid remainingPrinterId, Guid remainingId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);

        _beforeUpdate.RunAsync = async ct =>
        {
            await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
            Toolhead rebound = await db.Toolheads.SingleAsync(t => t.Id == reboundId, ct);
            rebound.CurrentSpoolId = 8;
            rebound.CurrentMaterial = "PETG";
            rebound.CurrentFilamentColor = "#222222";
            Printer switched = await db.Printers.SingleAsync(p => p.Id == switchedPrinterId, ct);
            switched.Backend = (int)PrinterBackend.Moonraker;
            await db.SaveChangesAsync(ct);
        };

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None);

        Assert.Equal(1, cleared);
        Toolhead rebound = await ReadToolheadAsync(reboundId);
        Assert.Equal((8, "PETG", "#222222"), (rebound.CurrentSpoolId, rebound.CurrentMaterial, rebound.CurrentFilamentColor));
        Toolhead native = await ReadToolheadAsync(nativeId);
        Assert.Equal((7, "PLA", "#111111"), (native.CurrentSpoolId, native.CurrentMaterial, native.CurrentFilamentColor));
        Assert.Null((await ReadToolheadAsync(remainingId)).CurrentSpoolId);
        _broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(remainingPrinterId, FilamentCoverageChangeReasons.SpoolBinding, It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeleteSpoolFromSpoolmanAsync_SourceChangesBeforeResponse_PreservesNewSourceBinding()
    {
        (_, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 8);
        using var handler = new DeleteHandler(async (request, ct) =>
        {
            Assert.Equal($"{CentralUrl}/api/v1/spool/7", request.RequestUri?.AbsoluteUri);
            _configuration["Spoolman:BaseUrl"] = "http://replacement-spoolman.local";
            await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
            Toolhead toolhead = await db.Toolheads.SingleAsync(t => t.Id == toolheadId, ct);
            toolhead.CurrentSpoolId = 7;
            toolhead.CurrentMaterial = "PETG";
            toolhead.CurrentFilamentColor = "#222222";
            await db.SaveChangesAsync(ct);
        });
        using var http = new HttpClient(handler);
        var requestSettings = new Mock<ISettingsService>();
        requestSettings.Setup(s => s.Get<SpoolmanSettings>()).Returns(new SpoolmanSettings { BaseUrl = CentralUrl });
        var service = new SpoolmanService(http, requestSettings.Object, NullLogger<SpoolmanService>.Instance,
            AppDbTestHelpers.PermissiveEgressGuard(), Cleaner());

        await service.DeleteSpoolFromSpoolmanAsync(7, CancellationToken.None);

        Toolhead persisted = await ReadToolheadAsync(toolheadId);
        Assert.Equal((7, "PETG", "#222222"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
        _broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_SourceChangesBeforeWrite_PreservesBinding()
    {
        (_, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);
        _beforeUpdate.RunAsync = async ct =>
        {
            await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
            db.AppSettingsEntities.Add(new AppSettingsEntity
            {
                Key = SpoolmanSettings.SectionName,
                SettingsJson = """{"baseUrl":"http://replacement-spoolman.local"}""",
            });
            await db.SaveChangesAsync(ct);
        };

        Assert.Equal(0, await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None));

        Toolhead persisted = await ReadToolheadAsync(toolheadId);
        Assert.Equal((7, "PLA", "#111111"), (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
        _broadcaster.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClearDeletedCentralSpoolAsync_ExistingSettingsRevisionChanges_RechecksSource(bool sameSource)
    {
        (_, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);
        await using AppDbContext seed = AppDbTestHelpers.CreateContext(_connection);
        seed.AppSettingsEntities.Add(new AppSettingsEntity
        {
            Key = SpoolmanSettings.SectionName,
            SettingsJson = """{"baseUrl":"http://spoolman.local"}""",
        });
        await seed.SaveChangesAsync();
        _beforeUpdate.RunAsync = async ct =>
        {
            await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
            AppSettingsEntity settings = await db.AppSettingsEntities.SingleAsync(s => s.Key == SpoolmanSettings.SectionName, ct);
            settings.SettingsJson = sameSource
                ? """{"baseUrl":"http://spoolman.local","barcodeScanDebugLoggingEnabled":true}"""
                : """{"baseUrl":"http://replacement-spoolman.local"}""";
            await db.SaveChangesAsync(ct);
        };

        Assert.Equal(sameSource ? 1 : 0, await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None));

        Toolhead persisted = await ReadToolheadAsync(toolheadId);
        Assert.Equal(sameSource ? (null, null, null) : ((int?)7, "PLA", "#111111"),
            (persisted.CurrentSpoolId, persisted.CurrentMaterial, persisted.CurrentFilamentColor));
    }

    [Fact]
    public async Task DeleteSpoolFromSpoolmanAsync_ImmediateCleanupExhausted_RecoversWithoutAnotherDelete()
    {
        (_, Guid deletedId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);
        (_, Guid replacementId) = Seed(PrinterBackend.PrusaLink, spoolId: 7);
        var recovered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _broadcaster.Setup(b => b.BroadcastPrinterChangedAsync(It.IsAny<Guid>(), FilamentCoverageChangeReasons.SpoolBinding,
                It.IsAny<CancellationToken>()))
            .Callback(() => recovered.TrySetResult())
            .Returns(Task.CompletedTask);
        int failures = 0;
        Task FailUpdateAsync(CancellationToken ct)
        {
            if (++failures < 2)
            {
                _beforeUpdate.RunAsync = FailUpdateAsync;
            }

            throw new TimeoutException("Database unavailable during immediate cleanup");
        }

        _beforeUpdate.RunAsync = FailUpdateAsync;
        var gate = new SpoolBindingMutationGate();
        DeletedSpoolReferenceCleaner cleaner = Cleaner();
        using var recovery = new DeletedSpoolCleanupRecovery(cleaner, gate, NullLogger<DeletedSpoolCleanupRecovery>.Instance);
        int deletes = 0;
        using var handler = new DeleteHandler((_, _) =>
        {
            Assert.Equal(1, ++deletes);
            return Task.CompletedTask;
        });
        using var http = new HttpClient(handler);
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.Get<SpoolmanSettings>()).Returns(new SpoolmanSettings { BaseUrl = CentralUrl });
        var service = new SpoolmanService(http, settings.Object, NullLogger<SpoolmanService>.Instance,
            AppDbTestHelpers.PermissiveEgressGuard(), cleaner, gate, recovery);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        CancellationToken ct = timeout.Token;

        await service.DeleteSpoolFromSpoolmanAsync(7, ct);
        Assert.Equal(2, failures);
        Assert.Equal(7, (await ReadToolheadAsync(deletedId)).CurrentSpoolId);
        await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        Toolhead replacement = await db.Toolheads.SingleAsync(t => t.Id == replacementId, ct);
        replacement.CurrentSpoolId = 8;
        replacement.CurrentMaterial = "PETG";
        replacement.CurrentFilamentColor = "#222222";
        await db.SaveChangesAsync(ct);

        await recovery.StartAsync(ct);
        try
        {
            await recovered.Task.WaitAsync(ct);
        }
        finally
        {
            await recovery.StopAsync(ct);
        }

        Toolhead persisted = await ReadToolheadAsync(deletedId);
        Assert.Null(persisted.CurrentSpoolId);
        Assert.Null(persisted.CurrentMaterial);
        Assert.Null(persisted.CurrentFilamentColor);
        replacement = await ReadToolheadAsync(replacementId);
        Assert.Equal((8, "PETG", "#222222"), (replacement.CurrentSpoolId, replacement.CurrentMaterial, replacement.CurrentFilamentColor));
        Assert.Equal(1, deletes);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
        _configuration.Dispose();
    }

    private DeletedSpoolReferenceCleaner Cleaner() => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        _configuration,
        NullLogger<DeletedSpoolReferenceCleaner>.Instance,
        _broadcaster.Object);

    private async Task<Toolhead> ReadToolheadAsync(Guid toolheadId)
    {
        await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        return await db.Toolheads.AsNoTracking().SingleAsync(t => t.Id == toolheadId);
    }

    private (Guid PrinterId, Guid ToolheadId) Seed(PrinterBackend backend, int spoolId)
    {
        using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = $"Maker {Guid.NewGuid():N}" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Model", ManufacturerId = manufacturer.Id };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"printer-{backend}-{spoolId}",
            ServerUrl = $"http://printer-{Guid.NewGuid():N}.local:7125",
            Backend = (int)backend,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
        };
        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Index = 0,
            Name = "T0",
            IsPrimary = true,
            CurrentSpoolId = spoolId,
            CurrentMaterial = "PLA",
            CurrentFilamentColor = "#111111",
        };
        printer.Toolheads.Add(toolhead);
        db.Manufacturers.Add(manufacturer);
        db.PrinterModels.Add(model);
        db.Printers.Add(printer);
        db.SaveChanges();
        return (printer.Id, toolhead.Id);
    }

    private sealed class BeforeToolheadUpdate : DbCommandInterceptor
    {
        public Func<CancellationToken, Task>? RunAsync { get; set; }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (RunAsync is { } run && command.CommandText.StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase))
            {
                RunAsync = null;
                await run(cancellationToken);
            }

            return result;
        }
    }

    private sealed class DeleteHandler(Func<HttpRequestMessage, CancellationToken, Task> beforeResponse) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await beforeResponse(request, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
    }
}
