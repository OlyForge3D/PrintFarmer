using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure;
using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Cameras;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.Printers;

/// <summary>
/// Covers issue #2338: <see cref="PrintersService.GetAllCompleteDtosAsync"/>'s DB-based spool
/// fallback (previously <c>BuildDbSpoolInfoAsync</c>, called uncached and sequentially once per
/// printer) must instead (1) coalesce repeated spool IDs across printers/requests through
/// <see cref="ISpoolmanStatusCache"/>, and (2) bound both the fan-out concurrency and the
/// per-lookup timeout so a single unreachable Spoolman call degrades one request instead of
/// multiplying N x the 30s <c>HttpClient.Timeout</c> across every offline printer.
/// </summary>
public sealed class PrintersServiceSpoolmanFallbackConcurrencyTests
{
    [Fact]
    public async Task GetAllCompleteDtosAsync_PrintersSharingSpoolId_AcrossTwoCallsWithinTtl_FetchesSpoolOnlyOnce()
    {
        // Three printers, all pointing at the SAME spool ID (repeated ID case) and all lacking a
        // cached status (so all three trigger the DB fallback). Two full GetAllCompleteDtosAsync
        // calls within the cache's 30s TTL must still only hit Spoolman once for that ID.
        const int SharedSpoolId = 42;
        List<Printer> printers =
        [
            CreatePrinter(spoolId: SharedSpoolId),
            CreatePrinter(spoolId: SharedSpoolId),
            CreatePrinter(spoolId: SharedSpoolId),
        ];

        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman
            .Setup(s => s.GetSpoolByIdAsync(SharedSpoolId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(SharedSpoolId, "Shared", "PLA", 900, null, false, FilamentName: "Shared"));

        SpoolmanStatusCache statusCache = CreateStatusCache(spoolman.Object, TimeProvider.System);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(db, printers, statusCache);

        CompletePrinterDto[] first = await service.GetAllCompleteDtosAsync(CancellationToken.None);
        CompletePrinterDto[] second = await service.GetAllCompleteDtosAsync(CancellationToken.None);

        first.Should().HaveCount(3);
        second.Should().HaveCount(3);
        first.Should().OnlyContain(dto => dto.SpoolInfo != null && dto.SpoolInfo.SpoolName == "Shared");
        second.Should().OnlyContain(dto => dto.SpoolInfo != null && dto.SpoolInfo.SpoolName == "Shared");

        // The whole point of #2338: distinct printers sharing a spool ID, across two separate
        // calls within the TTL, must be coalesced into a single upstream Spoolman call -- not
        // once per printer per call (which would be 6 calls here under the old behavior).
        spoolman.Verify(
            s => s.GetSpoolByIdAsync(SharedSpoolId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetAllCompleteDtosAsync_OneBlackHoledSpool_DoesNotDelayOtherPrintersOrExceedBoundedTimeout()
    {
        // Four printers with DISTINCT spool IDs (the realistic fleet case per #2338 -- ID
        // repetition alone does not help here). One spool's upstream lookup never completes
        // (simulating an unreachable/black-holed Spoolman); the other three resolve immediately.
        List<Printer> printers =
        [
            CreatePrinter(spoolId: 1),
            CreatePrinter(spoolId: 2),
            CreatePrinter(spoolId: 3), // black-holed
            CreatePrinter(spoolId: 4),
        ];

        var neverCompletes = new TaskCompletionSource<SpoolmanSpoolDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman.Setup(s => s.GetSpoolByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(1, "One", "PLA", 900, null, false, FilamentName: "One"));
        _ = spoolman.Setup(s => s.GetSpoolByIdAsync(2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(2, "Two", "PETG", 800, null, false, FilamentName: "Two"));
#pragma warning disable VSTHRD003 // Intentional: this Task represents an upstream call that never
        // completes during the test, simulating a black-holed Spoolman.
        _ = spoolman.Setup(s => s.GetSpoolByIdAsync(3, It.IsAny<CancellationToken>()))
            .Returns(() => neverCompletes.Task);
#pragma warning restore VSTHRD003
        _ = spoolman.Setup(s => s.GetSpoolByIdAsync(4, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(4, "Four", "ABS", 700, null, false, FilamentName: "Four"));

        SpoolmanStatusCache statusCache = CreateStatusCache(spoolman.Object, TimeProvider.System);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(db, printers, statusCache);

        var stopwatch = Stopwatch.StartNew();
        CompletePrinterDto[] dtos = await service.GetAllCompleteDtosAsync(CancellationToken.None);
        stopwatch.Stop();

        // Old sequential behavior would have blocked for up to 30s (the ISpoolmanService typed
        // client's HttpClient.Timeout) on printer #3 alone, on top of the other three. The fix's
        // bounded per-lookup timeout is a few seconds; 15s is a generous ceiling that still proves
        // this isn't anywhere near the old N x 30s (or even a single unbounded 30s) worst case.
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(15));

        dtos.Should().HaveCount(4);
        GetDto(dtos, printers[0]).SpoolInfo.Should().BeEquivalentTo(
            new { ActiveSpoolId = 1, SpoolName = "One", Material = "PLA" },
            options => options.ExcludingMissingMembers());
        GetDto(dtos, printers[1]).SpoolInfo.Should().BeEquivalentTo(
            new { ActiveSpoolId = 2, SpoolName = "Two", Material = "PETG" },
            options => options.ExcludingMissingMembers());
        GetDto(dtos, printers[3]).SpoolInfo.Should().BeEquivalentTo(
            new { ActiveSpoolId = 4, SpoolName = "Four", Material = "ABS" },
            options => options.ExcludingMissingMembers());

        // The black-holed printer degrades to a "we know a spool is assigned but couldn't reach
        // Spoolman" placeholder instead of hanging the whole request -- it must not be null and
        // must not carry the still-pending upstream's data.
        PrinterSpoolInfoDto? blackHoled = GetDto(dtos, printers[2]).SpoolInfo;
        blackHoled.Should().NotBeNull();
        blackHoled!.ActiveSpoolId.Should().Be(3);
        blackHoled.HasActiveSpool.Should().BeTrue();
        blackHoled.SpoolName.Should().BeNull();
    }

    [Fact]
    public async Task GetAllCompleteDtosAsync_MoreThanCapDistinctSpoolIds_NeverExceedsBoundedFanOutConcurrency()
    {
        // Twelve printers, twelve DISTINCT spool IDs -- more than the fallback's bounded
        // parallelism cap. Every upstream lookup is slow-but-successful (not black-holed), so this
        // test isolates and directly measures the fan-out concurrency bound itself (the
        // SemaphoreSlim cap), rather than the per-lookup timeout covered by the black-hole test
        // above. Regressing to unbounded Task.WhenAll fan-out (or back to fully sequential calls)
        // would both be caught here: unbounded fan-out blows past the cap, sequential execution
        // collapses concurrency to 1.
        const int PrinterCount = 12;
        List<Printer> printers = [.. Enumerable.Range(1, PrinterCount).Select(id => CreatePrinter(spoolId: id))];

        var active = 0;
        var maxObserved = 0;
        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman
            .Setup(s => s.GetSpoolByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>(async (id, ct) =>
            {
                int current = Interlocked.Increment(ref active);
                InterlockedMax(ref maxObserved, current);
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(150), ct);
                    return new SpoolmanSpoolDto(id, $"Spool{id}", "PLA", 900, null, false, FilamentName: $"Spool{id}");
                }
                finally
                {
                    _ = Interlocked.Decrement(ref active);
                }
            });

        SpoolmanStatusCache statusCache = CreateStatusCache(spoolman.Object, TimeProvider.System);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(db, printers, statusCache);

        var stopwatch = Stopwatch.StartNew();
        CompletePrinterDto[] dtos = await service.GetAllCompleteDtosAsync(CancellationToken.None);
        stopwatch.Stop();

        dtos.Should().HaveCount(PrinterCount);
        dtos.Should().OnlyContain(dto => dto.SpoolInfo != null && dto.SpoolInfo.SpoolName != null);

        // The fallback's bounded parallelism cap (MaxConcurrentSpoolLookups in PrintersService) is
        // 8 -- asserting <= 8 here (rather than hardcoding == 8) keeps the test resilient to a
        // deliberate future change to the constant while still catching an unbounded fan-out
        // regression. Asserting > 1 proves this genuinely ran concurrently, not sequentially.
        maxObserved.Should().BeGreaterThan(1, "the fallback must fan out concurrently, not sequentially");
        maxObserved.Should().BeLessThanOrEqualTo(8, "the fallback's SemaphoreSlim must bound concurrent upstream Spoolman calls");

        // With 12 distinct IDs against a cap of 8, two waves of ~150ms each easily fit well under
        // a single old-style 30s HttpClient.Timeout, let alone 12 sequential 30s calls.
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GetAllCompleteDtosAsync_SpoolOnPrimaryToolheadOnly_ReportsToolheadSpool()
    {
        // The spool is assigned to the primary toolhead, as on the Materials panel. The list
        // fallback must report it instead of "no spool".
        Printer printer = CreatePrinter(spoolId: 0);
        printer.Toolheads =
        [
            new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Index = 0,
                IsPrimary = true,
                ToolheadType = ToolheadType.Physical,
                CurrentSpoolId = 110,
            },
        ];

        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman
            .Setup(s => s.GetSpoolByIdAsync(110, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(110, "Black ASA", "ASA", 640, null, true, FilamentName: "Black ASA"));

        SpoolmanStatusCache statusCache = CreateStatusCache(spoolman.Object, TimeProvider.System);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(db, [printer], statusCache);

        CompletePrinterDto[] dtos = await service.GetAllCompleteDtosAsync(CancellationToken.None);

        GetDto(dtos, printer).SpoolInfo.Should().BeEquivalentTo(
            new { HasActiveSpool = true, ActiveSpoolId = 110, Material = "ASA" },
            options => options.ExcludingMissingMembers());
    }

    [Fact]
    public async Task GetPrinterDtoAsync_BackendUnavailable_OfflineDtoReportsToolheadSpool()
    {
        Printer printer = CreatePrinter(spoolId: 0);
        printer.Toolheads =
        [
            new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Index = 0,
                IsPrimary = true,
                ToolheadType = ToolheadType.Physical,
                CurrentSpoolId = 110,
            },
        ];
        var statusClient = new Mock<IPrinterStatusClient>();
        _ = statusClient
            .Setup(c => c.GetPrinterDtoAsync(It.IsAny<Printer>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("backend down"));
        var factory = new Mock<IPrinterStatusClientFactory>();
        _ = factory.Setup(f => f.GetStatusClient(It.IsAny<int>())).Returns(statusClient.Object);

        SpoolmanStatusCache statusCache = CreateStatusCache(Mock.Of<ISpoolmanService>(), TimeProvider.System);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(db, [printer], statusCache, factory.Object);

        PrinterDto dto = await service.GetPrinterDtoAsync(printer.Id, CancellationToken.None);

        dto.SpoolInfo.Should().BeEquivalentTo(
            new { HasActiveSpool = true, ActiveSpoolId = 110 },
            options => options.ExcludingMissingMembers());
    }

    [Fact]
    public async Task SetActiveSpoolAsync_Clear_ClearsSingleSourceToolheadSpool()
    {
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db, [printer], CreateStatusCache(Mock.Of<ISpoolmanService>(), TimeProvider.System));
        long revisionBefore = printer.ConfigurationRevision;

        CommandResult result = await service.SetActiveSpoolAsync(printer.Id, null, CancellationToken.None);

        result.Success.Should().BeTrue();
        Toolhead toolhead = printer.Toolheads.Single();
        toolhead.CurrentSpoolId.Should().BeNull();
        toolhead.CurrentMaterial.Should().BeNull();
        PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(printer).Should().BeNull();
        // The unit of work is mocked; flush the real context so its revision rules run.
        _ = await db.SaveChangesAsync();
        printer.ConfigurationRevision.Should().Be(
            revisionBefore, "spool unload must not invalidate bed-clear acknowledgements");
    }

    [Fact]
    public async Task SetActiveSpoolAsync_Set_ReplacesSingleSourceToolheadSpool()
    {
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db, [printer], CreateStatusCache(Mock.Of<ISpoolmanService>(), TimeProvider.System));
        long revisionBefore = printer.ConfigurationRevision;

        CommandResult result = await service.SetActiveSpoolAsync(printer.Id, 200, CancellationToken.None);

        result.Success.Should().BeTrue();
        printer.Toolheads.Single().CurrentSpoolId.Should().Be(200);
        PrinterLoadedSpoolResolver.ResolvePrinterSpoolId(printer).Should().Be(200);
        // The unit of work is mocked; flush the real context so its revision rules run.
        _ = await db.SaveChangesAsync();
        printer.ConfigurationRevision.Should().Be(
            revisionBefore, "spool bind must not invalidate bed-clear acknowledgements");
    }

    [Fact]
    public async Task SetToolheadSpoolAsync_ExistingToolhead_DoesNotBumpConfigurationRevision()
    {
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman
            .Setup(s => s.GetSpoolByIdAsync(200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(200, "Red PETG", "PETG", 800, "#FF0000", false, FilamentName: "Red PETG"));
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db,
            [printer],
            CreateStatusCache(spoolman.Object, TimeProvider.System),
            spoolmanService: spoolman.Object);
        long revisionBefore = printer.ConfigurationRevision;

        CommandResult result = await service.SetToolheadSpoolAsync(
            printer.Id, 0, 200, null, SpoolBindPolicy.Direct, CancellationToken.None);

        result.Success.Should().BeTrue(result.Message);
        printer.Toolheads.Single().CurrentSpoolId.Should().Be(200);
        _ = await db.SaveChangesAsync();
        printer.ConfigurationRevision.Should().Be(
            revisionBefore, "toolhead spool bind must not invalidate bed-clear acknowledgements");
    }

    [Fact]
    public async Task ClearToolheadSpoolAsync_ExistingToolhead_DoesNotBumpConfigurationRevision()
    {
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db, [printer], CreateStatusCache(Mock.Of<ISpoolmanService>(), TimeProvider.System));
        long revisionBefore = printer.ConfigurationRevision;

        CommandResult result = await service.ClearToolheadSpoolAsync(printer.Id, 0, CancellationToken.None);

        result.Success.Should().BeTrue();
        printer.Toolheads.Single().CurrentSpoolId.Should().BeNull();
        _ = await db.SaveChangesAsync();
        printer.ConfigurationRevision.Should().Be(
            revisionBefore, "toolhead spool unload must not invalidate bed-clear acknowledgements");
    }

    [Fact]
    public async Task SetActiveSpoolAsync_PrinterWithoutToolheads_CreatesPrimaryToolheadAndPreservesColorHash()
    {
        Printer printer = CreatePrinter(spoolId: 0);
        long revisionBefore = printer.ConfigurationRevision;
        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman
            .Setup(s => s.GetSpoolByIdAsync(200, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(200, "Red PETG", "PETG", 800, "#FF0000", false, FilamentName: "Red PETG"));
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db,
            [printer],
            CreateStatusCache(spoolman.Object, TimeProvider.System),
            spoolmanService: spoolman.Object);

        CommandResult result = await service.SetActiveSpoolAsync(printer.Id, 200, CancellationToken.None);

        result.Success.Should().BeTrue();
        Toolhead toolhead = printer.Toolheads.Should().ContainSingle().Subject;
        toolhead.Index.Should().Be(0);
        toolhead.IsPrimary.Should().BeTrue();
        toolhead.ToolheadType.Should().Be(ToolheadType.Physical);
        toolhead.CurrentSpoolId.Should().Be(200);
        toolhead.CurrentMaterial.Should().Be("PETG");
        toolhead.CurrentFilamentColor.Should().Be("#FF0000");
        // Materializing a toolhead is a topology change; the context bumps the revision on save.
        // The mocked repository skips AddToolheads, so stage the insert as it would.
        db.Entry(toolhead).State = EntityState.Added;
        _ = await db.SaveChangesAsync();
        printer.ConfigurationRevision.Should().BeGreaterThan(revisionBefore);
    }

    [Fact]
    public async Task SetActiveSpoolAsync_SpoolLoadedOnAnotherPrintersToolhead_IsRejectedWithoutMutation()
    {
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        Toolhead otherPrintersToolhead = new()
        {
            Id = Guid.NewGuid(),
            PrinterId = Guid.NewGuid(),
            Index = 1,
            ToolheadType = ToolheadType.MmuGate,
            CurrentSpoolId = 200,
            Printer = new Printer { Name = "Other printer" },
        };
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db,
            [printer],
            CreateStatusCache(Mock.Of<ISpoolmanService>(), TimeProvider.System),
            spoolHolders: [otherPrintersToolhead]);

        CommandResult result = await service.SetActiveSpoolAsync(printer.Id, 200, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Contain("Other printer");
        printer.Toolheads.Single().CurrentSpoolId.Should().Be(110);
    }

    [Fact]
    public async Task SetActiveSpoolAsync_SpoolMirroredOnSamePrintersToolhead_IsAccepted()
    {
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        Toolhead sameMachineGate = new()
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Index = 1,
            ToolheadType = ToolheadType.MmuGate,
            CurrentSpoolId = 200,
        };
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db,
            [printer],
            CreateStatusCache(Mock.Of<ISpoolmanService>(), TimeProvider.System),
            spoolHolders: [sameMachineGate]);

        CommandResult result = await service.SetActiveSpoolAsync(printer.Id, 200, CancellationToken.None);

        result.Success.Should().BeTrue();
    }

    [Fact]
    public async Task GetAllCompleteDtosAsync_CachedStatusWithoutSpoolmanSpool_ReportsManagedToolheadSpool()
    {
        // HICKS-3948-03: Moonraker without a Spoolman active spool caches HasActiveSpool:false.
        // That must not mask the spool assigned on the printer's toolhead.
        Printer printer = CreatePrinterWithPrimaryToolheadSpool(110);
        var spoolman = new Mock<ISpoolmanService>();
        _ = spoolman
            .Setup(s => s.GetSpoolByIdAsync(110, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(110, "Black ASA", "ASA", 640, "#000000", true, FilamentName: "Black ASA"));
        Dictionary<Guid, PrinterStatusDto> cached = new()
        {
            [printer.Id] = new PrinterStatusDto(
                printer.Id,
                IsOnline: true,
                State: "standby",
                SpoolInfo: new PrinterSpoolInfoDto(HasActiveSpool: false)),
        };
        await using AppDbContext db = CreateDbContext();
        PrintersService service = await CreateServiceAsync(
            db,
            [printer],
            CreateStatusCache(spoolman.Object, TimeProvider.System),
            cachedStatuses: cached);

        CompletePrinterDto[] dtos = await service.GetAllCompleteDtosAsync(CancellationToken.None);

        GetDto(dtos, printer).SpoolInfo.Should().BeEquivalentTo(
            new { HasActiveSpool = true, ActiveSpoolId = 110, Material = "ASA", ColorHex = "#000000" },
            options => options.ExcludingMissingMembers());
    }

    private static Printer CreatePrinterWithPrimaryToolheadSpool(int toolheadSpoolId)
    {
        Printer printer = CreatePrinter(spoolId: 0);
        printer.Toolheads =
        [
            new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Index = 0,
                IsPrimary = true,
                ToolheadType = ToolheadType.Physical,
                CurrentSpoolId = toolheadSpoolId,
                CurrentMaterial = "ASA",
            },
        ];
        return printer;
    }

    private static void InterlockedMax(ref int target, int candidate)
    {
        int initial;
        do
        {
            initial = Volatile.Read(ref target);
            if (candidate <= initial)
            {
                return;
            }
        }
        while (Interlocked.CompareExchange(ref target, candidate, initial) != initial);
    }

    private static CompletePrinterDto GetDto(IReadOnlyCollection<CompletePrinterDto> dtos, Printer printer) =>
        dtos.Single(d => d.Id == printer.Id);

    private static Printer CreatePrinter(int spoolId)
    {
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"Printer-{spoolId}",
            ServerUrl = $"http://printer-{spoolId}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
        };
        if (spoolId > 0)
        {
            printer.Toolheads =
            [
                new Toolhead
                {
                    Id = Guid.NewGuid(),
                    PrinterId = printer.Id,
                    Index = 0,
                    IsPrimary = true,
                    ToolheadType = ToolheadType.Physical,
                    CurrentSpoolId = spoolId,
                },
            ];
        }

        return printer;
    }

    private static AppDbContext CreateDbContext()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PrintersServiceSpoolmanFallbackConcurrencyTests_{Guid.NewGuid():N}")
            .Options;

        return new AppDbContext(options);
    }

    private static SpoolmanStatusCache CreateStatusCache(ISpoolmanService spoolmanService, TimeProvider timeProvider)
    {
        var services = new ServiceCollection();
        _ = services.AddScoped(_ => spoolmanService);
        ServiceProvider provider = services.BuildServiceProvider();
        return new SpoolmanStatusCache(
            new MemoryCache(new MemoryCacheOptions()),
            timeProvider,
            provider.GetRequiredService<IServiceScopeFactory>());
    }

    private static async Task<PrintersService> CreateServiceAsync(
        AppDbContext db,
        List<Printer> printers,
        ISpoolmanStatusCache statusCache,
        IPrinterStatusClientFactory? statusClientFactory = null,
        ISpoolmanService? spoolmanService = null,
        IReadOnlyList<Toolhead>? spoolHolders = null,
        Dictionary<Guid, PrinterStatusDto>? cachedStatuses = null)
    {
        db.Printers.AddRange(printers);
        await db.SaveChangesAsync();

        var printersRepository = new Mock<IPrintersRepository>();
        _ = printersRepository
            .Setup(r => r.GetAllWithIncludesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(printers);
        _ = printersRepository
            .Setup(r => r.FindByIdWithIncludesAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => printers.SingleOrDefault(p => p.Id == id));
        _ = printersRepository
            .Setup(r => r.FindByIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => printers.SingleOrDefault(p => p.Id == id));
        _ = printersRepository
            .Setup(r => r.FindByIdWithToolheadsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => printers.SingleOrDefault(p => p.Id == id));
        _ = printersRepository
            .Setup(r => r.FindToolheadsByCurrentSpoolIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(spoolHolders ?? []);

        var camerasRepository = new Mock<ICameraRepository>();
        _ = camerasRepository
            .Setup(r => r.GetEnabledAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _ = camerasRepository
            .Setup(r => r.GetByPrinterIdAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var unitOfWork = new Mock<IUnitOfWork>();
        _ = unitOfWork.Setup(u => u.Printers).Returns(printersRepository.Object);
        _ = unitOfWork.Setup(u => u.Cameras).Returns(camerasRepository.Object);

        var statusReader = new Mock<IPrinterStatusCacheReader>();
        _ = statusReader
            .Setup(r => r.GetAllStatuses())
            .Returns(cachedStatuses ?? new Dictionary<Guid, PrinterStatusDto>());

        return new PrintersService(
            unitOfWork.Object,
            db,
            Mock.Of<IBackendClientFactory>(),
            Mock.Of<IBackendCapabilityFactory>(),
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            statusClientFactory ?? Mock.Of<IPrinterStatusClientFactory>(),
            statusReader.Object,
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            spoolmanService ?? Mock.Of<ISpoolmanService>(MockBehavior.Strict),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<Farm.Infrastructure.Services.StorageManagement.IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>(),
            coverageBroadcaster: null,
            activityAccumulator: null,
            configuration: null,
            membershipNotifier: null,
            spoolmanStatusCache: statusCache);
    }
}
