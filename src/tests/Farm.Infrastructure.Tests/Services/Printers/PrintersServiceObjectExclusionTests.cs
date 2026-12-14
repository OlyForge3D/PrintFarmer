using Farm.Infrastructure.Contracts.Printers;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Printers;

public class PrintersServiceObjectExclusionTests
{
    [Fact]
    public async Task ExcludePrintJobObjectAsync_RejectsReissuedDispatchForSameJobAndFile()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        var state = new PrinterDispatchState { PrinterId = printer.Id, ActiveJobId = Guid.NewGuid() };
        var first = new QueueDispatchAttempt { Id = Guid.NewGuid(), PrinterId = printer.Id, PrintJobId = state.ActiveJobId };
        var next = new QueueDispatchAttempt { Id = Guid.NewGuid(), PrinterId = printer.Id, PrintJobId = state.ActiveJobId };
        state.ActiveDispatchAttemptId = first.Id;
        db.AddRange(state, first, next);
        await db.SaveChangesAsync();
        var objects = new PrintJobObjectListDto(printer.Id, "plate.gcode", [new PrintJobObjectDto("cube")]);
        Mock<ISupportsObjectExclusion> client = CreateObjectExclusionClient(objects);
        PrintersService service = CreateService(db, printer, client);
        PrintJobObjectListDto snapshot = (await service.GetPrintJobObjectsAsync(printer.Id, default))!;
        snapshot.RunId.Should().Be(first.Id);
        var confirmation = new ExcludePrintJobObjectRequest("cube", snapshot.JobName, snapshot.RunId);

        state.ActiveDispatchAttemptId = next.Id;
        await db.SaveChangesAsync();

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, confirmation, default);
        result.Should().BeOfType<PrintJobRunChangedResult>();
        client.Verify(c => c.ExcludeObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("LegacyControlOwnership", true)]
    [InlineData("ExternalControlOwnership", true)]
    [InlineData("Queue", false)]
    public async Task ExcludePrintJobObjectAsync_PreservesLegacyRunAcrossPauseOrUnrelatedAttempt(string path, bool sameJob)
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        var state = new PrinterDispatchState { PrinterId = printer.Id, ActiveJobId = Guid.NewGuid() };
        db.Add(state);
        await db.SaveChangesAsync();
        var objects = new PrintJobObjectListDto(printer.Id, "plate.gcode", [new PrintJobObjectDto("cube")]);
        Mock<ISupportsObjectExclusion> client = CreateObjectExclusionClient(objects);
        client.Setup(c => c.ExcludeObjectAsync(printer.BackendUrl, "cube", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        PrintersService service = CreateService(db, printer, client);
        PrintJobObjectListDto snapshot = (await service.GetPrintJobObjectsAsync(printer.Id, default))!;
        snapshot.RunId.Should().Be(state.ActiveJobId);

        var attempt = new QueueDispatchAttempt
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            PrintJobId = sameJob ? state.ActiveJobId : Guid.NewGuid(),
            StartPathKind = path,
        };
        state.ActiveDispatchAttemptId = attempt.Id;
        db.Add(attempt);
        await db.SaveChangesAsync();

        var confirmation = new ExcludePrintJobObjectRequest("cube", snapshot.JobName, snapshot.RunId);
        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, confirmation, default);
        result.Success.Should().BeTrue();
        client.Verify(c => c.ExcludeObjectAsync(printer.BackendUrl, "cube", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(123d, true)]
    [InlineData(124d, false)]
    [InlineData(null, false)]
    public async Task ExcludePrintJobObjectAsync_RequiresConfirmedPrinterStartEvenWithSameManagedJob(double? start, bool expected)
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        var job = Guid.NewGuid();
        db.Add(new PrinterDispatchState { PrinterId = printer.Id, ActiveJobId = job });
        await db.SaveChangesAsync();
        var objects = new PrintJobObjectListDto(printer.Id, "plate.gcode", [new PrintJobObjectDto("cube")], JobStartTime: start);
        Mock<ISupportsObjectExclusion> client = CreateObjectExclusionClient(objects);
        client.Setup(c => c.ExcludeObjectAsync(printer.BackendUrl, "cube", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        PrintersService service = CreateService(db, printer, client);
        var confirmation = new ExcludePrintJobObjectRequest("cube", objects.JobName, job, 123);

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, confirmation, default);

        result.Success.Should().Be(expected);
        client.Verify(c => c.ExcludeObjectAsync(It.IsAny<string>(), "cube", It.IsAny<CancellationToken>()), Times.Exactly(expected ? 1 : 0));
    }

    [Fact]
    public async Task ExcludePrintJobObjectAsync_WhenNoActiveJob_ReturnsFailureAndDoesNotSend()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        Mock<ISupportsObjectExclusion> objectExclusionClient = CreateObjectExclusionClient(
            new PrintJobObjectListDto(printer.Id, null, Array.Empty<PrintJobObjectDto>()));
        PrintersService service = CreateService(db, printer, objectExclusionClient);

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, "cube", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Be("No active printing job is available for object exclusion.");
        objectExclusionClient.Verify(c => c.ExcludeObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExcludePrintJobObjectAsync_WhenObjectIsUnknown_ReturnsFailureAndDoesNotSend()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        Mock<ISupportsObjectExclusion> objectExclusionClient = CreateObjectExclusionClient(
            new PrintJobObjectListDto(
                printer.Id,
                "plate.gcode",
                new[] { new PrintJobObjectDto("cube", IsExcluded: false, IsCurrent: true) }));
        PrintersService service = CreateService(db, printer, objectExclusionClient);

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, "sphere", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Be("Object 'sphere' was not found in the current print job.");
        objectExclusionClient.Verify(c => c.ExcludeObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExcludePrintJobObjectAsync_WhenObjectIsAlreadyExcluded_ReturnsFailureAndDoesNotSend()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        Mock<ISupportsObjectExclusion> objectExclusionClient = CreateObjectExclusionClient(
            new PrintJobObjectListDto(
                printer.Id,
                "plate.gcode",
                new[] { new PrintJobObjectDto("cube", IsExcluded: true, IsCurrent: false) }));
        PrintersService service = CreateService(db, printer, objectExclusionClient);

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, "cube", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.Message.Should().Be("Object 'cube' is already excluded.");
        objectExclusionClient.Verify(c => c.ExcludeObjectAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExcludePrintJobObjectAsync_WhenObjectNameHasSurroundingWhitespace_SendsExactName()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        const string objectName = " cube ";
        Mock<ISupportsObjectExclusion> objectExclusionClient = CreateObjectExclusionClient(
            new PrintJobObjectListDto(
                printer.Id,
                "plate.gcode",
                new[] { new PrintJobObjectDto(objectName, IsExcluded: false, IsCurrent: true) }));
        objectExclusionClient
            .Setup(c => c.ExcludeObjectAsync(It.IsAny<string>(), objectName, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        PrintersService service = CreateService(db, printer, objectExclusionClient);

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, objectName, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Message.Should().Be("Object ' cube ' skipped");
        objectExclusionClient.Verify(c => c.ExcludeObjectAsync(It.IsAny<string>(), objectName, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExcludePrintJobObjectAsync_WhenPausedJobHasObject_SendsCommand()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        Mock<ISupportsObjectExclusion> objectExclusionClient = CreateObjectExclusionClient(
            new PrintJobObjectListDto(
                printer.Id,
                "paused-plate.gcode",
                new[] { new PrintJobObjectDto("cube", IsExcluded: false, IsCurrent: true) }));
        objectExclusionClient
            .Setup(c => c.ExcludeObjectAsync(It.IsAny<string>(), "cube", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        PrintersService service = CreateService(db, printer, objectExclusionClient);

        CommandResult result = await service.ExcludePrintJobObjectAsync(printer.Id, "cube", CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Message.Should().Be("Object 'cube' skipped");
        objectExclusionClient.Verify(c => c.GetJobObjectsForValidationAsync("http://moonraker.local:7125", It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()), Times.Once);
        objectExclusionClient.Verify(c => c.ExcludeObjectAsync("http://moonraker.local:7125", "cube", It.IsAny<CancellationToken>()), Times.Once);
        printer.FrontendUrl.Should().Be("http://moonraker.local");
    }

    [Fact]
    public async Task GetPrintJobObjectsAsync_AddsTrustedPlateAreaFromPrinterConfiguration()
    {
        await using AppDbContext db = CreateDbContext();
        Printer printer = CreatePrinter();
        printer.PrintablePolygonJson = """[{"x":0,"y":0},{"x":250,"y":0},{"x":250,"y":210},{"x":0,"y":210}]""";
        Mock<ISupportsObjectExclusion> objectExclusionClient = CreateObjectExclusionClient(
            new PrintJobObjectListDto(
                Guid.Empty,
                "plate.gcode",
                new[] { new PrintJobObjectDto("cube", Center: new PrintJobPointDto(10, 10)) }));
        PrintersService service = CreateService(db, printer, objectExclusionClient);

        PrintJobObjectListDto? result = await service.GetPrintJobObjectsAsync(printer.Id, CancellationToken.None);

        result.Should().NotBeNull();
        result!.PrinterId.Should().Be(printer.Id);
        result.PrintableArea.Should().NotBeNull();
        result.PrintableArea!.Source.Should().Be(PrintJobPlateAreaSource.PrintableArea);
        result.PrintableArea.Polygon.Should().HaveCount(4);
    }

    private static AppDbContext CreateDbContext()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"PrintersServiceObjectExclusionTests_{Guid.NewGuid():N}")
            .Options;

        return new AppDbContext(options);
    }

    private static Printer CreatePrinter() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Moonraker",
        ServerUrl = "http://moonraker.local",
        BackendPort = 7125,
        FrontendPort = 80,
        Backend = (int)PrinterBackend.Moonraker,
    };

    private static Mock<ISupportsObjectExclusion> CreateObjectExclusionClient(PrintJobObjectListDto? objects)
    {
        var backendClient = new Mock<IBackendClient>();
        Mock<ISupportsObjectExclusion> objectExclusionClient = backendClient.As<ISupportsObjectExclusion>();
        objectExclusionClient
            .Setup(c => c.GetCurrentJobObjectsAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(objects);
        objectExclusionClient
            .Setup(c => c.GetJobObjectsForValidationAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(objects);

        return objectExclusionClient;
    }

    private static PrintersService CreateService(
        AppDbContext db,
        Printer printer,
        Mock<ISupportsObjectExclusion> objectExclusionClient)
    {
        var printersRepository = new Mock<IPrintersRepository>();
        printersRepository
            .Setup(r => r.FindByIdAsync(printer.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);

        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(u => u.Printers).Returns(printersRepository.Object);

        var backendClientFactory = new Mock<IBackendClientFactory>();
        backendClientFactory
            .Setup(f => f.GetClient(PrinterBackend.Moonraker))
            .Returns((IBackendClient)objectExclusionClient.Object);

        return new PrintersService(
            unitOfWork.Object,
            db,
            backendClientFactory.Object,
            Mock.Of<IBackendCapabilityFactory>(),
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            Mock.Of<IPrinterStatusClientFactory>(),
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<Farm.Infrastructure.Services.Interfaces.ISpoolmanService>(),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<Farm.Infrastructure.Services.StorageManagement.IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>());
    }
}
