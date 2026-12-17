using System.Data.Common;
using System.Net;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services;

public sealed class DeletedSpoolReferenceCleanerTests : IDisposable
{
    private const string CentralUrl = "http://spoolman.local";
    private const string OtherUrl = "http://replacement-spoolman.local";
    private readonly SqliteConnection _connection = AppDbTestHelpers.CreateOpenSqliteConnection();
    private readonly ServiceProvider _provider;
    private readonly Mock<IFilamentCoverageBroadcaster> _broadcaster = new();
    private readonly BeforeToolheadUpdate _beforeUpdate = new();

    public DeletedSpoolReferenceCleanerTests()
    {
        AppDbTestHelpers.CreateContext(_connection, ensureCreated: true).Dispose();
        _provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connection).AddInterceptors(_beforeUpdate))
            .BuildServiceProvider();
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_CentralBinding_ClearsFullTupleAndBroadcasts()
    {
        (Guid printerId, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync("HTTP://SPOOLMAN.local/", 7, CancellationToken.None);

        Assert.Equal(1, cleared);
        Assert.Equal(((int?)null, (string?)null, (string?)null, (string?)null), Tuple(await ReadToolheadAsync(toolheadId)));
        _broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(printerId, FilamentCoverageChangeReasons.SpoolBinding, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_OnlyMatchingSourceAndId_IsCleared()
    {
        (Guid deletedPrinter, Guid deleted) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);
        (_, Guid otherSource) = Seed(PrinterBackend.PrusaLink, spoolId: 7, OtherUrl);
        (_, Guid legacy) = Seed(PrinterBackend.PrusaLink, spoolId: 7, source: null);
        (_, Guid native) = Seed(PrinterBackend.Moonraker, spoolId: 7, source: null);
        (_, Guid otherId) = Seed(PrinterBackend.PrusaLink, spoolId: 8, CentralUrl);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None);

        Assert.Equal(1, cleared);
        Assert.Equal(((int?)null, (string?)null, (string?)null, (string?)null), Tuple(await ReadToolheadAsync(deleted)));
        Assert.Equal(((int?)7, (string?)OtherUrl, (string?)"PLA", (string?)"#111111"), Tuple(await ReadToolheadAsync(otherSource)));
        Assert.Equal(((int?)7, (string?)null, (string?)"PLA", (string?)"#111111"), Tuple(await ReadToolheadAsync(legacy)));
        Assert.Equal(((int?)7, (string?)null, (string?)"PLA", (string?)"#111111"), Tuple(await ReadToolheadAsync(native)));
        Assert.Equal(((int?)8, (string?)CentralUrl, (string?)"PLA", (string?)"#111111"), Tuple(await ReadToolheadAsync(otherId)));
        _broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(deletedPrinter, FilamentCoverageChangeReasons.SpoolBinding, It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_SourcePathDiffersOnlyByCase_IsNotCleared()
    {
        (_, Guid upper) = Seed(PrinterBackend.PrusaLink, spoolId: 7, "http://host/FarmA");
        (_, Guid lower) = Seed(PrinterBackend.PrusaLink, spoolId: 7, "http://host/farma");

        Assert.Equal(1, await Cleaner().ClearDeletedCentralSpoolAsync("http://host/farma", 7, CancellationToken.None));

        Assert.Equal(((int?)7, (string?)"http://host/FarmA", (string?)"PLA", (string?)"#111111"), Tuple(await ReadToolheadAsync(upper)));
        Assert.Null((await ReadToolheadAsync(lower)).CurrentSpoolId);
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_ThenReplacementBind_ReplacementSurvives()
    {
        (_, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);

        Assert.Equal(1, await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None));
        await RebindAsync(toolheadId, 7, OtherUrl, CancellationToken.None);

        Assert.Equal(((int?)7, (string?)OtherUrl, (string?)"PETG", (string?)"#222222"), Tuple(await ReadToolheadAsync(toolheadId)));
    }

    [Fact]
    public async Task ClearDeletedCentralSpoolAsync_ReplacementBoundBeforeUpdate_ReplacementSurvives()
    {
        (_, Guid reboundId) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);
        (Guid remainingPrinterId, Guid remainingId) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);
        _beforeUpdate.RunAsync = ct => RebindAsync(reboundId, 7, OtherUrl, ct);

        int cleared = await Cleaner().ClearDeletedCentralSpoolAsync(CentralUrl, 7, CancellationToken.None);

        Assert.Equal(1, cleared);
        Assert.Equal(((int?)7, (string?)OtherUrl, (string?)"PETG", (string?)"#222222"), Tuple(await ReadToolheadAsync(reboundId)));
        Assert.Null((await ReadToolheadAsync(remainingId)).CurrentSpoolId);
        _broadcaster.Verify(
            b => b.BroadcastPrinterChangedAsync(remainingPrinterId, FilamentCoverageChangeReasons.SpoolBinding, It.IsAny<CancellationToken>()),
            Times.Once);
        _broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DeleteSpoolFromSpoolmanAsync_SourceChangesBeforeResponse_PreservesNewSourceBinding()
    {
        (_, Guid toolheadId) = Seed(PrinterBackend.PrusaLink, spoolId: 8, CentralUrl);
        using var handler = new DeleteHandler(async (request, ct) =>
        {
            Assert.Equal($"{CentralUrl}/api/v1/spool/7", request.RequestUri?.AbsoluteUri);
            await RebindAsync(toolheadId, 7, OtherUrl, ct);
        });
        using var http = new HttpClient(handler);
        var requestSettings = new Mock<ISettingsService>();
        requestSettings.Setup(s => s.Get<SpoolmanSettings>()).Returns(new SpoolmanSettings { BaseUrl = CentralUrl });
        var service = new SpoolmanService(http, requestSettings.Object, NullLogger<SpoolmanService>.Instance,
            AppDbTestHelpers.PermissiveEgressGuard(), Cleaner());

        await service.DeleteSpoolFromSpoolmanAsync(7, CancellationToken.None);

        Assert.Equal(((int?)7, (string?)OtherUrl, (string?)"PETG", (string?)"#222222"), Tuple(await ReadToolheadAsync(toolheadId)));
        _broadcaster.VerifyNoOtherCalls();
    }
    [Fact]
    public async Task DeleteSpoolFromSpoolmanAsync_ImmediateCleanupExhausted_RecoversWithoutAnotherDelete()
    {
        (_, Guid deletedId) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);
        (_, Guid replacementId) = Seed(PrinterBackend.PrusaLink, spoolId: 7, CentralUrl);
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
        await RebindAsync(replacementId, 8, CentralUrl, ct);

        await recovery.StartAsync(ct);
        try
        {
            await recovered.Task.WaitAsync(ct);
        }
        finally
        {
            await recovery.StopAsync(ct);
        }

        Assert.Equal(((int?)null, (string?)null, (string?)null, (string?)null), Tuple(await ReadToolheadAsync(deletedId)));
        Assert.Equal(((int?)8, (string?)CentralUrl, (string?)"PETG", (string?)"#222222"), Tuple(await ReadToolheadAsync(replacementId)));
        Assert.Equal(1, deletes);
    }

    public void Dispose()
    {
        _provider.Dispose();
        _connection.Dispose();
    }

    private DeletedSpoolReferenceCleaner Cleaner() => new(
        _provider.GetRequiredService<IServiceScopeFactory>(),
        NullLogger<DeletedSpoolReferenceCleaner>.Instance,
        _broadcaster.Object);

    private async Task<Toolhead> ReadToolheadAsync(Guid toolheadId)
    {
        await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        return await db.Toolheads.AsNoTracking().SingleAsync(t => t.Id == toolheadId);
    }

    private static (int? Id, string? Source, string? Material, string? Color) Tuple(Toolhead toolhead) =>
        (toolhead.CurrentSpoolId, toolhead.CurrentSpoolSource, toolhead.CurrentMaterial, toolhead.CurrentFilamentColor);

    private async Task RebindAsync(Guid toolheadId, int spoolId, string source, CancellationToken ct)
    {
        await using AppDbContext db = AppDbTestHelpers.CreateContext(_connection);
        Toolhead toolhead = await db.Toolheads.SingleAsync(t => t.Id == toolheadId, ct);
        toolhead.CurrentSpoolId = spoolId;
        toolhead.CurrentSpoolSource = source;
        toolhead.CurrentMaterial = "PETG";
        toolhead.CurrentFilamentColor = "#222222";
        await db.SaveChangesAsync(ct);
    }

    private (Guid PrinterId, Guid ToolheadId) Seed(PrinterBackend backend, int spoolId, string? source)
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
            CurrentSpoolSource = source,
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
