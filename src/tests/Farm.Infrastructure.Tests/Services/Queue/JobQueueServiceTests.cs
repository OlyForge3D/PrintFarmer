using System.ComponentModel.DataAnnotations;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Repositories.Queue;
using Farm.Infrastructure.Services.PartsInventory;
using Farm.Infrastructure.Services.PrinterGroups;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Settings;
using Farm.Infrastructure.Tests.Builders;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Infrastructure.Tests.Services.Queue;

/// <summary>
/// Comprehensive tests for JobQueueService covering critical business logic paths
/// Target: 85%+ code coverage for job queue operations
/// </summary>
public class JobQueueServiceTests
{
    private readonly Mock<IQueueRepository> _mockRepo;
    private readonly Mock<IQueueDataService> _mockDataService;
    private readonly Mock<ILogger<JobQueueService>> _mockLogger;
    private readonly JobQueueService _sut; // System Under Test

    public JobQueueServiceTests()
    {
        _mockRepo = new Mock<IQueueRepository>();
        _mockDataService = new Mock<IQueueDataService>();
        _mockLogger = new Mock<ILogger<JobQueueService>>(MockBehavior.Loose);
        _sut = new JobQueueService(_mockRepo.Object, _mockDataService.Object, _mockLogger.Object);
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_WithNullRepository_ThrowsArgumentNullException()
    {
        // Act & Assert
        System.Action act = () => new JobQueueService(null!, _mockDataService.Object, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_WithNullDataService_ThrowsArgumentNullException()
    {
        // Act & Assert
        System.Action act = () => new JobQueueService(_mockRepo.Object, null!, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Constructor_WithNullLogger_ThrowsArgumentNullException()
    {
        // Act & Assert
        System.Action act = () => new JobQueueService(_mockRepo.Object, _mockDataService.Object, null!);
        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region GetQueueOverviewAsync Tests

    [Fact]
    public async Task GetQueueOverviewAsync_WithNoPrinters_ReturnsEmptyList()
    {
        // Arrange
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer>());
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, null, null, CancellationToken.None);

        // Assert
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithAvailablePrinter_ReturnsOverview()
    {
        // Arrange
        Printer printer = new PrinterBuilder()
            .WithName("Test Printer")
            .AsOnlineAndReady()
            .Build();

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, null, null, CancellationToken.None);

        // Assert
        result.Should().HaveCount(1);
        result[0].PrinterId.Should().Be(printer.Id);
        result[0].PrinterName.Should().Be("Test Printer");
        result[0].IsAvailable.Should().BeTrue();
        result[0].QueuedJobsCount.Should().Be(0);
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithQueuedJobs_CalculatesEstimatedCompletion()
    {
        // Arrange
        Printer printer = new PrinterBuilder().AsOnlineAndReady().Build();
        PrintJob queuedJob = new PrintJobBuilder()
            .WithAssignedPrinterId(printer.Id)
            .WithEstimatedPrintTime(TimeSpan.FromHours(2))
            .AsQueued()
            .Build();

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob> { queuedJob });

        // Act
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, null, null, CancellationToken.None);

        // Assert
        result.Should().HaveCount(1);
        result[0].QueuedJobsCount.Should().Be(1);
        result[0].EstimatedCompletionTime.Should().NotBeNull();
        result[0].EstimatedCompletionTime.Should().BeCloseTo(DateTime.UtcNow.AddHours(2), TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithCurrentJobAndQueuedJobs_UsesElapsedTimeForEstimate()
    {
        // Arrange
        Printer printer = new PrinterBuilder().AsOnlineAndReady().Build();
        var currentJob = new PrintJob
        {
            Id = Guid.NewGuid(),
            AssignedPrinterId = printer.Id,
            EstimatedPrintTime = TimeSpan.FromHours(2),
            ActualStartTime = DateTime.UtcNow.AddMinutes(-60),
            Status = PrintJobStatus.Printing
        };
        var queuedJob = new PrintJob
        {
            Id = Guid.NewGuid(),
            AssignedPrinterId = printer.Id,
            EstimatedPrintTime = TimeSpan.FromMinutes(30),
            Status = PrintJobStatus.Queued
        };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob> { currentJob, queuedJob });

        // Act
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, null, null, CancellationToken.None);

        // Assert
        result.Should().HaveCount(1);
        DateTime? estimate = result[0].EstimatedCompletionTime;
        estimate.Should().NotBeNull();
        estimate.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(90), TimeSpan.FromMinutes(2));
    }

    #endregion

    #region GetQueueOverviewAsync Filtering Tests

    [Fact]
    public async Task GetQueueOverviewAsync_WithNozzleFilter_ReturnsOnlyMatchingPrinters()
    {
        // Arrange - Create printer with 0.4mm nozzle
        var nozzleModel = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Brass 0.4", Diameter = 0.4 };
        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModelId = nozzleModel.Id,
            NozzleModel = nozzleModel,
            NozzleDiameter = nozzleModel.Diameter,
            SupportedMaterials = new[] { "PLA", "PETG" }
        };
        Printer printerWith04 = new PrinterBuilder()
            .WithName("Printer 0.4mm")
            .AsOnlineAndReady()
            .Build();
        printerWith04.Toolheads = new List<Toolhead> { toolhead };

        // Create printer with 0.6mm nozzle
        var nozzle06 = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Brass 0.6", Diameter = 0.6 };
        var toolhead06 = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModelId = nozzle06.Id,
            NozzleModel = nozzle06,
            NozzleDiameter = nozzle06.Diameter,
            SupportedMaterials = new[] { "PLA", "PETG" }
        };
        Printer printerWith06 = new PrinterBuilder()
            .WithName("Printer 0.6mm")
            .AsOnlineAndReady()
            .Build();
        printerWith06.Toolheads = new List<Toolhead> { toolhead06 };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printerWith04, printerWith06 });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by 0.4mm nozzle
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, 0.4m, null, CancellationToken.None);

        // Assert - Only 0.4mm printer returned
        result.Should().HaveCount(1);
        result[0].PrinterName.Should().Be("Printer 0.4mm");
        result[0].NozzleDiameter.Should().BeApproximately(0.4, 0.01);
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithNozzleFilter_ExcludesPrintersWithoutNozzleConfigured()
    {
        // Arrange - Printer with no nozzle configured (NozzleModel is null)
        var toolheadNoNozzle = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModel = null, // No nozzle configured
            SupportedMaterials = new[] { "PLA" }
        };
        Printer printerNoNozzle = new PrinterBuilder()
            .WithName("Printer No Nozzle")
            .AsOnlineAndReady()
            .Build();
        printerNoNozzle.Toolheads = new List<Toolhead> { toolheadNoNozzle };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printerNoNozzle });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by 0.4mm nozzle
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, 0.4m, null, CancellationToken.None);

        // Assert - Printer without nozzle configured is excluded
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithNozzleFilter_UsesToleranceForMatching()
    {
        // Arrange - Printer with 0.401mm nozzle (within 0.01mm tolerance)
        var nozzleModel = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Brass 0.4", Diameter = 0.401 };
        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModel = nozzleModel,
            NozzleDiameter = nozzleModel.Diameter,
            SupportedMaterials = new[] { "PLA" }
        };
        Printer printer = new PrinterBuilder()
            .WithName("Printer Within Tolerance")
            .AsOnlineAndReady()
            .Build();
        printer.Toolheads = new List<Toolhead> { toolhead };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by exactly 0.4mm
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, 0.4m, null, CancellationToken.None);

        // Assert - Printer matches due to tolerance
        result.Should().HaveCount(1);
        result[0].PrinterName.Should().Be("Printer Within Tolerance");
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithMaterialFilter_OrdersSupportingPrintersFirstWithoutExcluding()
    {
        // Arrange - Printer that supports PCTG
        var toolheadPCTG = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            SupportedMaterials = new[] { "PLA", "PETG", "PCTG", "ABS" }
        };
        Printer printerWithPCTG = new PrinterBuilder()
            .WithName("PCTG Printer")
            .AsOnlineAndReady()
            .Build();
        printerWithPCTG.Toolheads = new List<Toolhead> { toolheadPCTG };

        // Printer that does NOT support PCTG
        var toolheadNoPCTG = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            SupportedMaterials = new[] { "PLA", "PETG" }
        };
        Printer printerWithoutPCTG = new PrinterBuilder()
            .WithName("Basic Printer")
            .AsOnlineAndReady()
            .Build();
        printerWithoutPCTG.Toolheads = new List<Toolhead> { toolheadNoPCTG };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printerWithoutPCTG, printerWithPCTG });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by PCTG material
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, null, "PCTG", CancellationToken.None);

        // Assert - material is advisory (issue #3947): both printers remain eligible targets,
        // with the PCTG-capable printer ranked first.
        result.Select(r => r.PrinterName).Should().Equal("PCTG Printer", "Basic Printer");
        result[0].SupportedMaterials.Should().Contain("PCTG");
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithMaterialFilter_IsCaseInsensitive()
    {
        // Arrange - Printer with "PCTG" in supported materials
        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            SupportedMaterials = new[] { "PLA", "PCTG" }
        };
        Printer printer = new PrinterBuilder()
            .WithName("Test Printer")
            .AsOnlineAndReady()
            .Build();
        printer.Toolheads = new List<Toolhead> { toolhead };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter with lowercase "pctg"
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, null, "pctg", CancellationToken.None);

        // Assert - Matches despite case difference
        result.Should().HaveCount(1);
        result[0].PrinterName.Should().Be("Test Printer");
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithModelFilter_CallsGetCompatiblePrinters()
    {
        // Arrange
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Qidi X-Plus 4" };
        Printer printer = new PrinterBuilder()
            .WithName("qp4-1")
            .WithModel(model)
            .AsOnlineAndReady()
            .Build();

        _mockDataService.Setup(x => x.GetCompatiblePrintersAsync("Qidi X-Plus 4", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by model name
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync("Qidi X-Plus 4", null, null, CancellationToken.None);

        // Assert
        _mockDataService.Verify(x => x.GetCompatiblePrintersAsync("Qidi X-Plus 4", It.IsAny<CancellationToken>()), Times.Once);
        _mockDataService.Verify(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()), Times.Never);
        result.Should().HaveCount(1);
        result[0].PrinterModel.Should().Be("Qidi X-Plus 4");
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithAllFilters_FiltersModelAndNozzleAndOrdersByMaterial()
    {
        // Arrange - Printer that matches all criteria: Qidi model, 0.4mm nozzle, PCTG material
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "QIDI X-Plus 4" };
        var nozzleModel = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Brass 0.4", Diameter = 0.4 };
        var matchingToolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModel = nozzleModel,
            NozzleDiameter = nozzleModel.Diameter,
            SupportedMaterials = new[] { "PLA", "PETG", "PCTG" }
        };
        Printer matchingPrinter = new PrinterBuilder()
            .WithName("qp4-1")
            .WithModel(model)
            .AsOnlineAndReady()
            .Build();
        matchingPrinter.Toolheads = new List<Toolhead> { matchingToolhead };

        // Printer with wrong nozzle
        var wrongNozzle = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Brass 0.6", Diameter = 0.6 };
        var wrongNozzleToolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModel = wrongNozzle,
            NozzleDiameter = wrongNozzle.Diameter,
            SupportedMaterials = new[] { "PLA", "PETG", "PCTG" }
        };
        Printer wrongNozzlePrinter = new PrinterBuilder()
            .WithName("qp4-2")
            .WithModel(model)
            .AsOnlineAndReady()
            .Build();
        wrongNozzlePrinter.Toolheads = new List<Toolhead> { wrongNozzleToolhead };

        // Printer with wrong material
        var wrongMaterialToolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModel = nozzleModel,
            NozzleDiameter = nozzleModel.Diameter,
            SupportedMaterials = new[] { "PLA", "PETG" } // No PCTG
        };
        Printer wrongMaterialPrinter = new PrinterBuilder()
            .WithName("qp4-3")
            .WithModel(model)
            .AsOnlineAndReady()
            .Build();
        wrongMaterialPrinter.Toolheads = new List<Toolhead> { wrongMaterialToolhead };

        // GetCompatiblePrintersAsync returns all Qidi printers (model filter)
        _mockDataService.Setup(x => x.GetCompatiblePrintersAsync("Qidi X-Plus 4", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { matchingPrinter, wrongNozzlePrinter, wrongMaterialPrinter });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by all three: model, nozzle, material
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync("Qidi X-Plus 4", 0.4m, "PCTG", CancellationToken.None);

        // Assert - the nozzle filter still excludes; material only orders (issue #3947).
        result.Select(r => r.PrinterName).Should().Equal("qp4-1", "qp4-3");
        result[0].NozzleDiameter.Should().BeApproximately(0.4, 0.01);
        result[0].SupportedMaterials.Should().Contain("PCTG");
    }

    [Fact]
    public async Task GetQueueOverviewAsync_WithNoMatchingPrinters_ReturnsEmptyList()
    {
        // Arrange - Printer that doesn't match the nozzle filter
        var nozzleModel = new NozzleModelDefinition { Id = Guid.NewGuid(), Name = "Brass 0.8", Diameter = 0.8 };
        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            Name = "Primary",
            IsPrimary = true,
            NozzleModel = nozzleModel,
            NozzleDiameter = nozzleModel.Diameter,
            SupportedMaterials = new[] { "PLA" }
        };
        Printer printer = new PrinterBuilder()
            .WithName("Test Printer")
            .AsOnlineAndReady()
            .Build();
        printer.Toolheads = new List<Toolhead> { toolhead };

        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockDataService.Setup(x => x.GetPrintJobsForPrintersAsync(It.IsAny<IEnumerable<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act - Filter by 0.4mm nozzle (printer has 0.8mm)
        IReadOnlyList<QueueOverviewDto> result = await _sut.GetQueueOverviewAsync(null, 0.4m, null, CancellationToken.None);

        // Assert - No matching printers
        result.Should().BeEmpty();
    }

    #endregion

    #region GetPrinterQueueAsync Tests

    [Fact]
    public async Task GetPrinterQueueAsync_WithNoJobs_ReturnsEmptyList()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        _mockDataService.Setup(x => x.GetPrintJobsForPrinterAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob>());

        // Act
        IReadOnlyList<JobQueuePrintJobDto> result = await _sut.GetPrinterQueueAsync(printerId, CancellationToken.None);

        // Assert
        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetPrinterQueueAsync_WithQueuedJobs_ReturnsOrderedByQueuePosition()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        PrintJob job1 = new PrintJobBuilder().WithQueuePosition(1).AsQueued().Build();
        PrintJob job2 = new PrintJobBuilder().WithQueuePosition(2).AsQueued().Build();

        _mockDataService.Setup(x => x.GetPrintJobsForPrinterAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob> { job2, job1 }); // Intentionally out of order

        // Act
        IReadOnlyList<JobQueuePrintJobDto> result = await _sut.GetPrinterQueueAsync(printerId, CancellationToken.None);

        // Assert
        result.Should().HaveCount(2);
        result[0].QueuePosition.Should().Be(1);
        result[^1].QueuePosition.Should().Be(2);
    }

    [Fact]
    public async Task GetPrinterQueueAsync_SetsQueuePositionForQueuedAndAssignedJobs()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        PrintJob queuedJob = new PrintJobBuilder().AsQueued().Build();
        PrintJob assignedJob = new PrintJobBuilder().AsAssigned().Build();
        PrintJob printingJob = new PrintJobBuilder().AsPrinting().Build();

        _mockDataService.Setup(x => x.GetPrintJobsForPrinterAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PrintJob> { queuedJob, assignedJob, printingJob });

        // Act
        IReadOnlyList<JobQueuePrintJobDto> result = await _sut.GetPrinterQueueAsync(printerId, CancellationToken.None);

        // Assert
        var queuedResults = result.Where(r => r.Status == PrintJobStatus.Queued || r.Status == PrintJobStatus.Assigned).ToList();
        queuedResults.Should().HaveCount(2);
        queuedResults[0].QueuePosition.Should().Be(1);
        queuedResults[1].QueuePosition.Should().Be(2);
    }

    #endregion

    #region AddJobToQueueAsync Tests

    [Fact]
    public async Task AddJobToQueueAsync_WithNullRequest_ThrowsArgumentNullException()
    {
        // Act & Assert
        Func<Task> act = async () => await _sut.AddJobToQueueAsync(null!, null, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithNonexistentGcodeFile_ReturnsNull()
    {
        // Arrange
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            Priority = 0
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((GcodeFile?)null);

        // Act
        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithNoAvailablePrinters_ReturnsNull()
    {
        // Arrange
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "test.gcode" };
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = null,
            Priority = 0
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer>());

        // Act
        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert - no compatible printer → null returned, job NOT created
        result.Should().BeNull();
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithModelAndOnlyUnavailableMatchingPrinter_AssignsThatPrinter()
    {
        // Issue #3668: availability ranks model-matched printers but never blocks admission.
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "micron.gcode" };
        Printer unavailable = new PrinterBuilder().AsOnlineAndReady().Build();
        unavailable.IsAvailable = false;
        var request = new QueuePrintJobDto { GcodeFileId = gcodeFile.Id, RequiredPrinterModel = "Micron 180" };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetPrintersMatchingModelAsync("Micron 180", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { unavailable });
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer>());
        _mockDataService.Setup(x => x.CountQueuedJobsForPrinterAsync(unavailable.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(7);

        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.AssignedPrinterId.Should().Be(unavailable.Id);
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithModel_PrefersReadyPrinterOverUnavailableOrOutOfService()
    {
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "micron.gcode" };
        Printer outOfService = new PrinterBuilder().AsOnlineAndReady().Build();
        outOfService.IsEnabled = false;
        Printer unavailable = new PrinterBuilder().AsOnlineAndReady().Build();
        unavailable.IsAvailable = false;
        Printer ready = new PrinterBuilder().AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto { GcodeFileId = gcodeFile.Id, RequiredPrinterModel = "Micron 180" };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetPrintersMatchingModelAsync("Micron 180", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { outOfService, unavailable, ready });
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { ready });

        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.AssignedPrinterId.Should().Be(ready.Id);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithModel_RanksReadinessThenQueueRoomThenMaterial()
    {
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "micron.gcode" };
        Printer notReadyWithRoom = new PrinterBuilder().AsOnlineAndReady().Build();
        notReadyWithRoom.IsAvailable = false;
        Printer readyFullQueueWithMaterial = new PrinterBuilder().AsOnlineAndReady().Build();
        readyFullQueueWithMaterial.Toolheads = new List<Toolhead>
        {
            new() { Id = Guid.NewGuid(), Name = "Primary", IsPrimary = true, SupportedMaterials = new[] { "ABS" } },
        };
        Printer readyWithRoomNoMaterial = new PrinterBuilder().AsOnlineAndReady().Build();
        readyWithRoomNoMaterial.Toolheads = new List<Toolhead>
        {
            new() { Id = Guid.NewGuid(), Name = "Primary", IsPrimary = true, SupportedMaterials = new[] { "PLA" } },
        };
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            RequiredPrinterModel = "Micron 180",
            RequiredMaterialType = "ABS",
        };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetPrintersMatchingModelAsync("Micron 180", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { notReadyWithRoom, readyFullQueueWithMaterial, readyWithRoomNoMaterial });
        _mockDataService.Setup(x => x.CountQueuedJobsForPrinterAsync(readyFullQueueWithMaterial.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer>());

        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.AssignedPrinterId.Should().Be(readyWithRoomNoMaterial.Id);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithModelAndOnlyOutOfServiceMatchingPrinter_ReturnsNull()
    {
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "micron.gcode" };
        Printer outOfService = new PrinterBuilder().AsOnlineAndReady().Build();
        outOfService.IsEnabled = false;
        var request = new QueuePrintJobDto { GcodeFileId = gcodeFile.Id, RequiredPrinterModel = "Micron 180" };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetPrintersMatchingModelAsync("Micron 180", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { outOfService });

        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().BeNull();
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueWithOutcomeAsync_WithModelAndOnlyMatchingPrinterAtQueueCap_StillQueues()
    {
        // Issue #3668: model-matched G-code may exceed the generic five-job queue cap.
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "micron.gcode" };
        Printer fullQueue = new PrinterBuilder().AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto { GcodeFileId = gcodeFile.Id, RequiredPrinterModel = "Micron 180" };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetPrintersMatchingModelAsync("Micron 180", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { fullQueue });
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { fullQueue });
        _mockDataService.Setup(x => x.CountQueuedJobsForPrinterAsync(fullQueue.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);

        QueueJobAddResult result = await _sut.AddJobToQueueWithOutcomeAsync(request, null, CancellationToken.None);

        result.FailureReason.Should().BeNull();
        result.Job.Should().NotBeNull();
        result.Job!.AssignedPrinterId.Should().Be(fullQueue.Id);
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddJobToQueueWithOutcomeAsync_WithoutModelAndAllPrintersAtQueueCap_RejectsForQueueCapacity()
    {
        // The model-matched exception (issue #3668) must not lift the generic cap for other jobs.
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "unknown-model.gcode" };
        Printer first = new PrinterBuilder().AsOnlineAndReady().Build();
        Printer second = new PrinterBuilder().AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto { GcodeFileId = gcodeFile.Id };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { first, second });
        _mockDataService.Setup(x => x.CountQueuedJobsForPrinterAsync(first.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);
        _mockDataService.Setup(x => x.CountQueuedJobsForPrinterAsync(second.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(6);

        QueueJobAddResult result = await _sut.AddJobToQueueWithOutcomeAsync(request, null, CancellationToken.None);

        result.Job.Should().BeNull();
        result.FailureReason.Should().Be(QueueJobAddFailureReason.QueueCapacity);
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WhenNoPrinterSupportsMaterial_StillAssignsAPrinter()
    {
        // Issue #3947: SupportedMaterials never excludes a printer from queue admission.
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "abs.gcode" };
        Printer printer = new PrinterBuilder().AsOnlineAndReady().Build();
        printer.Toolheads = new List<Toolhead>
        {
            new() { Id = Guid.NewGuid(), Name = "Primary", IsPrimary = true, SupportedMaterials = new[] { "PLA" } },
        };
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            RequiredMaterialType = "ABS",
            Priority = 0,
        };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.AssignedPrinterId.Should().Be(printer.Id);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WhenOnePrinterSupportsMaterial_PrefersThatPrinter()
    {
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "abs.gcode" };
        Printer mismatched = new PrinterBuilder().AsOnlineAndReady().Build();
        mismatched.Toolheads = new List<Toolhead>
        {
            new() { Id = Guid.NewGuid(), Name = "Primary", IsPrimary = true, SupportedMaterials = new[] { "PLA" } },
        };
        Printer supporting = new PrinterBuilder().AsOnlineAndReady().Build();
        supporting.Toolheads = new List<Toolhead>
        {
            new() { Id = Guid.NewGuid(), Name = "Primary", IsPrimary = true, SupportedMaterials = new[] { "ABS" } },
        };
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            RequiredMaterialType = "ABS",
            Priority = 0,
        };
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { mismatched, supporting });

        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.AssignedPrinterId.Should().Be(supporting.Id);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithValidRequest_CreatesJobAndReturnsDto()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "test.gcode",
            FileName = "test.gcode",
            EstimatedPrintTimeMinutes = 120,
            EstimatedFilamentWeightG = 25.5
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.High
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });
        _mockRepo.Setup(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockRepo.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Act
        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.GcodeFileId.Should().Be(gcodeFile.Id);
        result.GcodeFileName.Should().Be("test.gcode");
        result.AssignedPrinterId.Should().Be(printerId);
        result.Status.Should().Be(PrintJobStatus.Queued);
        result.Priority.Should().Be(PrintJobPriority.High);
        result.QueuePosition.Should().Be(1);
        result.EstimatedPrintTime.Should().Be(TimeSpan.FromMinutes(120));
        result.EstimatedFilamentUsage.Should().Be(25.5);

        _mockRepo.Verify(x => x.AddAsync(It.Is<PrintJob>(j =>
            j.GcodeFileId == gcodeFile.Id &&
            j.AssignedPrinterId == printerId &&
            j.Status == PrintJobStatus.Queued &&
            j.Priority == (int)PrintJobPriority.High
        ), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithDeadline_MapsDeadlineToCreatedJobAndDto()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        DateTime deadline = DateTime.UtcNow.AddHours(6);
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "deadline-test.gcode",
            FileName = "deadline-test.gcode"
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Normal,
            DeadlineAtUtc = deadline
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.DeadlineAtUtc.Should().BeCloseTo(deadline, TimeSpan.FromSeconds(1));
        _mockRepo.Verify(x => x.AddAsync(
            It.Is<PrintJob>(j => j.DeadlineAtUtc.HasValue && j.DeadlineAtUtc.Value == deadline),
            It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithRequireDeadlineEnabledAndNoDeadline_ThrowsValidationException()
    {
        // Arrange
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "required-deadline.gcode",
            FileName = "required-deadline.gcode"
        };

        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            Priority = PrintJobPriority.Normal
        };

        Mock<ISettingsService> settingsService = new();
        settingsService.Setup(x => x.Get<QueuePlanningSettings>())
            .Returns(new QueuePlanningSettings
            {
                RequireDeadline = true
            });

        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            settingsService: settingsService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { new PrinterBuilder().WithId(Guid.NewGuid()).AsOnlineAndReady().Build() });

        // Act
        Func<Task> act = async () => await sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ValidationException>()
            .WithMessage("*Deadline is required by queue policy.*");
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithMissingQueuePlanningSettingsAndNoDeadline_ThrowsValidationException()
    {
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "missing-settings.gcode",
            FileName = "missing-settings.gcode"
        };

        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            Priority = PrintJobPriority.Normal
        };

        Mock<ISettingsService> settingsService = new();
        settingsService.Setup(x => x.Get<QueuePlanningSettings>())
            .Returns((QueuePlanningSettings)null!);

        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            settingsService: settingsService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { new PrinterBuilder().WithId(Guid.NewGuid()).AsOnlineAndReady().Build() });

        Func<Task> act = async () => await sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>()
            .WithMessage("*Deadline is required by queue policy.*");
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithDefaultDeadlineHoursAndNoDeadline_AppliesDefaultDeadline()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "default-deadline.gcode",
            FileName = "default-deadline.gcode"
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Normal
        };

        Mock<ISettingsService> settingsService = new();
        settingsService.Setup(x => x.Get<QueuePlanningSettings>())
            .Returns(new QueuePlanningSettings
            {
                DefaultDeadlineHours = 2,
                RequireDeadline = false,
                MinimumLeadHours = 0
            });

        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            settingsService: settingsService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        DateTime startedAt = DateTime.UtcNow;

        // Act
        JobQueuePrintJobDto? result = await sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.DeadlineAtUtc.Should().NotBeNull();
        result.DeadlineAtUtc!.Value.Should().BeOnOrAfter(startedAt.AddHours(2).AddSeconds(-2));
        result.DeadlineAtUtc!.Value.Should().BeOnOrBefore(DateTime.UtcNow.AddHours(2).AddSeconds(2));
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithFakeClock_DefaultDeadlineIsAnchoredToInjectedClock()
    {
        DateTimeOffset now = new(2031, 4, 5, 6, 7, 8, TimeSpan.Zero);
        (JobQueueService sut, QueuePrintJobDto request) = CreateDeadlineClockScenario(
            now,
            new QueuePlanningSettings { DefaultDeadlineHours = 2, RequireDeadline = false, MinimumLeadHours = 0 });

        JobQueuePrintJobDto? result = await sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        result.Should().NotBeNull();
        result!.DeadlineAtUtc.Should().Be(now.UtcDateTime.AddHours(2));
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithFakeClock_MinimumLeadTimeIsMeasuredFromInjectedClock()
    {
        DateTimeOffset now = new(2031, 4, 5, 6, 7, 8, TimeSpan.Zero);
        (JobQueueService sut, QueuePrintJobDto request) = CreateDeadlineClockScenario(
            now,
            new QueuePlanningSettings { RequireDeadline = false, MinimumLeadHours = 2 });

        // Far in the future on the wall clock, but inside the lead window on the injected clock.
        request.DeadlineAtUtc = now.UtcDateTime.AddHours(1);

        Func<Task> act = () => sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private (JobQueueService Sut, QueuePrintJobDto Request) CreateDeadlineClockScenario(
        DateTimeOffset now,
        QueuePlanningSettings planningSettings)
    {
        Guid printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "clock-deadline.gcode",
            FileName = "clock-deadline.gcode",
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Normal,
        };

        Mock<ISettingsService> settingsService = new();
        settingsService.Setup(x => x.Get<QueuePlanningSettings>()).Returns(planningSettings);
        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            settingsService: settingsService.Object,
            timeProvider: new ManualTimeProvider(now));
        return (sut, request);
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithMinimumLeadHoursAndDeadlineTooSoon_ThrowsValidationException()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "lead-time.gcode",
            FileName = "lead-time.gcode"
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Normal,
            DeadlineAtUtc = DateTime.UtcNow.AddHours(1)
        };

        Mock<ISettingsService> settingsService = new();
        settingsService.Setup(x => x.Get<QueuePlanningSettings>())
            .Returns(new QueuePlanningSettings
            {
                MinimumLeadHours = 4
            });

        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            settingsService: settingsService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        Func<Task> act = async () => await sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ValidationException>()
            .WithMessage("*at least 4 hour(s) in the future*");
    }

    [Fact]
    public async Task AddJobToQueueAsync_WithHighPriority_AssignsHigherPriority()
    {
        // Arrange
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile { Id = Guid.NewGuid(), FileName = "urgent.gcode" };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Urgent
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        JobQueuePrintJobDto? result = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Priority.Should().Be(PrintJobPriority.Urgent);
    }

    #endregion

    #region AddJobToQueueAsync ACL Tests

    [Fact]
    public async Task AddJobToQueueAsync_UserWithGroupAccess_QueuesJob()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            FileName = "test.gcode",
            PrinterGroupId = groupId
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = 0
        };

        var mockGroupService = new Mock<IPrinterGroupService>();
        mockGroupService
            .Setup(x => x.CanUserSubmitToGroupAsync(groupId, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sut = new JobQueueService(
            _mockRepo.Object, _mockDataService.Object, _mockLogger.Object,
            printerGroupService: mockGroupService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        JobQueuePrintJobDto? result = await sut.AddJobToQueueAsync(request, userId, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        mockGroupService.Verify(x => x.CanUserSubmitToGroupAsync(groupId, userId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AddJobToQueueAsync_UserWithoutGroupAccess_ThrowsAccessDenied()
    {
        // Arrange
        var userId = Guid.NewGuid();
        var groupId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            FileName = "test.gcode",
            PrinterGroupId = groupId
        };
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            Priority = 0
        };

        var mockGroupService = new Mock<IPrinterGroupService>();
        mockGroupService
            .Setup(x => x.CanUserSubmitToGroupAsync(groupId, userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var sut = new JobQueueService(
            _mockRepo.Object, _mockDataService.Object, _mockLogger.Object,
            printerGroupService: mockGroupService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);

        // Act
        Func<Task> act = async () => await sut.AddJobToQueueAsync(request, userId, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<QueueGroupAccessDeniedException>();
        _mockRepo.Verify(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueAsync_NullUserId_SkipsAclCheck()
    {
        // Arrange — system/API-key caller (userId = null) should bypass ACL
        var groupId = Guid.NewGuid();
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            FileName = "test.gcode",
            PrinterGroupId = groupId
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = 0
        };

        var mockGroupService = new Mock<IPrinterGroupService>();

        var sut = new JobQueueService(
            _mockRepo.Object, _mockDataService.Object, _mockLogger.Object,
            printerGroupService: mockGroupService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        JobQueuePrintJobDto? result = await sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        // Assert — job queued, ACL never consulted
        result.Should().NotBeNull();
        mockGroupService.Verify(x => x.CanUserSubmitToGroupAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AddJobToQueueAsync_NoGroupOnFile_SkipsAclCheck()
    {
        // Arrange — GcodeFile with no PrinterGroupId → open to all
        var userId = Guid.NewGuid();
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            FileName = "test.gcode",
            PrinterGroupId = null
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = 0
        };

        var mockGroupService = new Mock<IPrinterGroupService>();

        var sut = new JobQueueService(
            _mockRepo.Object, _mockDataService.Object, _mockLogger.Object,
            printerGroupService: mockGroupService.Object);

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        JobQueuePrintJobDto? result = await sut.AddJobToQueueAsync(request, userId, CancellationToken.None);

        // Assert — job queued, ACL never consulted
        result.Should().NotBeNull();
        mockGroupService.Verify(x => x.CanUserSubmitToGroupAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region GetJobAsync Tests

    [Fact]
    public async Task GetJobAsync_WithNonexistentId_ReturnsNull()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrintJob?)null);

        // Act
        JobQueuePrintJobDto? result = await _sut.GetJobAsync(jobId, CancellationToken.None);

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetJobAsync_WithExistingJob_ReturnsDto()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder()
            .WithName("Test Job")
            .AsQueued()
            .Build();

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        JobQueuePrintJobDto? result = await _sut.GetJobAsync(job.Id, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Id.Should().Be(job.Id);
        result.Status.Should().Be(PrintJobStatus.Queued);
    }

    // #714: harvestedAt must round-trip through JobQueuePrintJobDto so mobile
    // clients can tell harvested jobs apart from unharvested completed jobs.
    [Fact]
    public async Task GetJobAsync_UnharvestedJob_ReturnsNullHarvestedAt()
    {
        PrintJob job = new PrintJobBuilder()
            .AsCompleted()
            .Build();
        job.HarvestedAt = null;

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        JobQueuePrintJobDto? result = await _sut.GetJobAsync(job.Id, CancellationToken.None);

        result.Should().NotBeNull();
        result!.HarvestedAt.Should().BeNull();
    }

    [Fact]
    public async Task GetJobAsync_HarvestedJob_ProjectsHarvestedAt()
    {
        DateTime harvestedAt = new(2026, 7, 15, 12, 34, 56, DateTimeKind.Utc);
        PrintJob job = new PrintJobBuilder()
            .AsCompleted()
            .Build();
        job.HarvestedAt = harvestedAt;

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        JobQueuePrintJobDto? result = await _sut.GetJobAsync(job.Id, CancellationToken.None);

        result.Should().NotBeNull();
        result!.HarvestedAt.Should().Be(harvestedAt);
    }

    // #1850: BlockedReasonCode must round-trip through JobQueuePrintJobDto
    // alongside FailureReason so refusals seen via queue-GET can be
    // translated to operator wording.
    [Fact]
    public async Task GetJobAsync_WithBlockedReasonCode_ProjectsBlockedReasonCode()
    {
        PrintJob job = new PrintJobBuilder()
            .WithName("Test Job")
            .AsQueued()
            .Build();
        job.BlockedReasonCode = JobBlockedReasonCode.FilamentCheckFailed;

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        JobQueuePrintJobDto? result = await _sut.GetJobAsync(job.Id, CancellationToken.None);

        result.Should().NotBeNull();
        result!.BlockedReasonCode.Should().Be(JobBlockedReasonCode.FilamentCheckFailed);
    }

    [Fact]
    public async Task GetJobAsync_WithoutBlockedReasonCode_ReturnsNullBlockedReasonCode()
    {
        PrintJob job = new PrintJobBuilder()
            .WithName("Test Job")
            .AsQueued()
            .Build();
        job.BlockedReasonCode = null;

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        JobQueuePrintJobDto? result = await _sut.GetJobAsync(job.Id, CancellationToken.None);

        result.Should().NotBeNull();
        result!.BlockedReasonCode.Should().BeNull();
    }

    [Fact]
    public async Task GetJobAsync_AfterOtherClientStartsAttemptB_HydratesLatestAttemptFence()
    {
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using AppDbContext db = new(options);
        PrintJob job = new PrintJobBuilder()
            .WithAssignedPrinterId(null)
            .AsQueued()
            .Build();
        Guid printerId = Guid.NewGuid();
        QueueDispatchAttempt attemptA = new()
        {
            Id = Guid.NewGuid(),
            PrintJobId = job.Id,
            PrinterId = printerId,
            AttemptNumber = 1,
            ActorSubject = "user:a",
            StartPathKind = "Manual",
            ClaimedAtUtc = DateTime.UtcNow.AddMinutes(-1),
            Outcome = DispatchAttemptOutcome.Accepted,
        };
        QueueDispatchAttempt attemptB = new()
        {
            Id = Guid.NewGuid(),
            PrintJobId = job.Id,
            PrinterId = printerId,
            AttemptNumber = 2,
            ActorSubject = "user:b",
            StartPathKind = "Manual",
            ClaimedAtUtc = DateTime.UtcNow,
            Outcome = DispatchAttemptOutcome.Unknown,
            RequiresReconciliation = true,
        };
        db.PrintJobs.Add(job);
        db.QueueDispatchAttempts.AddRange(attemptA, attemptB);
        await db.SaveChangesAsync();
        _mockDataService
            .Setup(service => service.GetPrintJobByIdAsync(
                job.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        JobQueueService service = new(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            db: db);

        JobQueuePrintJobDto? result =
            await service.GetJobAsync(job.Id, CancellationToken.None);

        result.Should().NotBeNull();
        result!.DispatchResult.Should().NotBeNull();
        result.DispatchResult!.AttemptId.Should().Be(attemptB.Id);
        result.DispatchResult.AttemptNumber.Should().Be(2);
        result.DispatchResult.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
    }

    #endregion

    #region RemoveJobAsync Tests

    [Fact]
    public async Task RemoveJobAsync_WithNonexistentJob_ReturnsFalse()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrintJob?)null);

        // Act
        bool result = await _sut.RemoveJobAsync(jobId, CancellationToken.None);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public async Task RemoveJobAsync_WithPrintingJob_ReturnsFalse()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsPrinting().Build();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        bool result = await _sut.RemoveJobAsync(job.Id, CancellationToken.None);

        // Assert
        result.Should().BeFalse();
        _mockRepo.Verify(x => x.RemoveAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RemoveJobAsync_WithCompletedJob_ReturnsFalse()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsCompleted().Build();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        bool result = await _sut.RemoveJobAsync(job.Id, CancellationToken.None);

        // Assert
        result.Should().BeFalse();
    }

    [Fact]
    public async Task RemoveJobAsync_WithQueuedJob_RemovesAndReturnsTrue()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        _mockRepo.Setup(x => x.RemoveAsync(job, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Act
        bool result = await _sut.RemoveJobAsync(job.Id, CancellationToken.None);

        // Assert
        result.Should().BeTrue();
        _mockRepo.Verify(x => x.RemoveAsync(job, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RemoveJobAsync_WithAssignedJob_RemovesAndReturnsTrue()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsAssigned().Build();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        bool result = await _sut.RemoveJobAsync(job.Id, CancellationToken.None);

        // Assert
        result.Should().BeTrue();
    }

    [Fact]
    public async Task RemoveJobAsync_WithQueuedJob_NotifiesMembershipChanged()
    {
        // #1731 PR #1741 review (Bishop): job hard-deletion never writes an outbox event,
        // so it must directly notify the membership notifier since the client's active
        // jobIds/projectIds snapshot changes on this transition.
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        _mockRepo.Setup(x => x.RemoveAsync(job, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var membershipNotifier = new Mock<IQueueSubscriptionMembershipNotifier>();
        membershipNotifier.Setup(x => x.NotifyMembershipChangedAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            membershipNotifier: membershipNotifier.Object);

        bool result = await service.RemoveJobAsync(job.Id, CancellationToken.None);

        result.Should().BeTrue();
        membershipNotifier.Verify(
            x => x.NotifyMembershipChangedAsync(It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region UpdateJobPriorityAsync Tests

    [Fact]
    public async Task UpdateJobPriorityAsync_WithNonexistentJob_ReturnsNull()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var request = new UpdateJobPriorityDto { Priority = (PrintJobPriority)10 };
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrintJob?)null);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobPriorityAsync(jobId, request, CancellationToken.None);

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task UpdateJobPriorityAsync_WithValidRequest_UpdatesPriorityAndReturnsDto()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder()
            .WithPriority(0)
            .AsQueued()
            .Build();
        var request = new UpdateJobPriorityDto { Priority = PrintJobPriority.High };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        _mockRepo.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobPriorityAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Priority.Should().Be(PrintJobPriority.High);
        job.Priority.Should().Be((int)PrintJobPriority.High);
        job.UpdatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(5));
        _mockRepo.Verify(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task UpdateJobPriorityAsync_WithFakeClock_StampsUpdatedAtFromInjectedClock()
    {
        DateTimeOffset now = new(2031, 4, 5, 6, 7, 8, TimeSpan.Zero);
        PrintJob job = new PrintJobBuilder()
            .WithPriority(0)
            .AsQueued()
            .Build();
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        _mockRepo.Setup(x => x.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            timeProvider: new ManualTimeProvider(now));

        JobQueuePrintJobDto? result = await sut.UpdateJobPriorityAsync(
            job.Id,
            new UpdateJobPriorityDto { Priority = PrintJobPriority.High },
            CancellationToken.None);

        result.Should().NotBeNull();
        job.UpdatedAt.Should().Be(now.UtcDateTime);
    }

    #endregion

    #region UpdateJobAsync Tests

    [Fact]
    public async Task UpdateJobAsync_WithNullRequest_ThrowsArgumentNullException()
    {
        // Act & Assert
        Func<Task> act = async () => await _sut.UpdateJobAsync(Guid.NewGuid(), null!, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task UpdateJobAsync_WithNonexistentJob_ReturnsNull()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var request = new UpdatePrintJobStatusDto
        {
            IfMatchJobRowVersion = Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
            Status = PrintJobStatus.Cancelled,
        };
        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((PrintJob?)null);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(jobId, request, CancellationToken.None);

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task UpdateJobAsync_WithStatusUpdate_UpdatesStatusAndReturnsDto()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var request = new UpdatePrintJobStatusDto { IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!), Status = PrintJobStatus.Cancelled };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Status.Should().Be(PrintJobStatus.Cancelled);
        job.Status.Should().Be(PrintJobStatus.Cancelled);
    }

    [Fact]
    public async Task UpdateJobAsync_WithPriorityUpdate_UpdatesPriority()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().WithPriority(0).AsQueued().Build();
        var request = new UpdatePrintJobStatusDto { IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!), Priority = PrintJobPriority.Urgent };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Priority.Should().Be(PrintJobPriority.Urgent);
        job.Priority.Should().Be((int)PrintJobPriority.Urgent);
    }

    [Fact]
    public async Task UpdateJobAsync_WithInvalidPrinterAssignment_ReturnsNull()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var invalidPrinterId = Guid.NewGuid();
        var request = new UpdatePrintJobStatusDto { IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!), AssignedPrinterId = invalidPrinterId };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer>()); // No printers available

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().BeNull();
    }

    [Fact]
    public async Task UpdateJobAsync_WithValidPrinterAssignment_UpdatesPrinterAndReloadsJob()
    {
        // Arrange
        var newPrinterId = Guid.NewGuid();
        Printer printer = new PrinterBuilder().WithId(newPrinterId).Build();
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var request = new UpdatePrintJobStatusDto { IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!), AssignedPrinterId = newPrinterId };

        _mockDataService.SetupSequence(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job) // First call
            .ReturnsAsync(job); // Second call after reload
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        job.AssignedPrinterId.Should().Be(newPrinterId);
        _mockDataService.Verify(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task UpdateJobAsync_WithFailureReason_SetsFailureReason()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var request = new UpdatePrintJobStatusDto
        {
            IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            Status = PrintJobStatus.Failed,
            FailureReason = "Printer communication lost"
        };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.Status.Should().Be(PrintJobStatus.Failed);
        result.FailureReason.Should().Be("Printer communication lost");
        job.FailureReason.Should().Be("Printer communication lost");
    }

    [Fact]
    public async Task UpdateJobAsync_WithActualFilamentUsage_UpdatesFilamentUsage()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var request = new UpdatePrintJobStatusDto
        {
            IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            Status = PrintJobStatus.Completed,
            ActualFilamentUsage = 28.3
        };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.ActualFilamentUsage.Should().Be(28.3);
        job.ActualFilamentUsage.Should().Be(28.3);
    }

    [Fact]
    public async Task UpdateJobAsync_WithDeadline_UpdatesDeadlineAndReturnsDto()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        DateTime deadline = DateTime.UtcNow.AddDays(2);
        var request = new UpdatePrintJobStatusDto
        {
            IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            DeadlineAtUtc = deadline
        };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        result!.DeadlineAtUtc.Should().BeCloseTo(deadline, TimeSpan.FromSeconds(1));
        job.DeadlineAtUtc.Should().BeCloseTo(deadline, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task UpdateJobAsync_WithMinimumLeadHoursAndDeadlineTooSoon_ThrowsValidationException()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var request = new UpdatePrintJobStatusDto
        {
            IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            DeadlineAtUtc = DateTime.UtcNow.AddHours(1)
        };

        Mock<ISettingsService> settingsService = new();
        settingsService.Setup(x => x.Get<QueuePlanningSettings>())
            .Returns(new QueuePlanningSettings
            {
                MinimumLeadHours = 3
            });

        var sut = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            settingsService: settingsService.Object);

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act
        Func<Task> act = async () => await sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ValidationException>()
            .WithMessage("*at least 3 hour(s) in the future*");
    }

    [Fact]
    public async Task UpdateJobAsync_AlwaysUpdatesUpdatedAtTimestamp()
    {
        // Arrange
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        DateTime oldUpdatedAt = job.UpdatedAt;
        var request = new UpdatePrintJobStatusDto { IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!), Priority = PrintJobPriority.High };

        _mockDataService.Setup(x => x.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(job);

        // Act - Wait a moment to ensure timestamp difference
        await Task.Delay(10);
        JobQueuePrintJobDto? result = await _sut.UpdateJobAsync(job.Id, request, CancellationToken.None);

        // Assert
        result.Should().NotBeNull();
        job.UpdatedAt.Should().BeAfter(oldUpdatedAt);
    }

    [Fact]
    public async Task AddJobToQueueAsync_AssignedJob_BroadcastsJobAssignmentAfterSave()
    {
        Guid printerId = Guid.NewGuid();
        GcodeFile gcode = new() { Id = Guid.NewGuid(), Name = "part.gcode", FileName = "part.gcode" };
        QueuePrintJobDto request = new() { GcodeFileId = gcode.Id, AssignedPrinterId = printerId };
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetGcodeFileAsync(gcode.Id, It.IsAny<CancellationToken>())).ReturnsAsync(gcode);
        _mockDataService.Setup(d => d.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        _mockDataService.Setup(d => d.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Printer { Id = printerId, Name = "printer" }]);
        MockSequence sequence = new();
        _mockRepo.InSequence(sequence).Setup(r => r.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        broadcaster.InSequence(sequence).Setup(b => b.BroadcastPrinterChangedAsync(
                printerId,
                FilamentCoverageChangeReasons.JobAssignment,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        JobQueueService service = CoverageService(broadcaster.Object);

        _ = await service.AddJobToQueueAsync(request, null, CancellationToken.None);

        broadcaster.VerifyAll();
    }

    [Fact]
    public async Task AddJobToQueueAsync_PersistenceFails_DoesNotBroadcastCoverage()
    {
        Guid printerId = Guid.NewGuid();
        GcodeFile gcode = new() { Id = Guid.NewGuid(), Name = "part.gcode", FileName = "part.gcode" };
        QueuePrintJobDto request = new() { GcodeFileId = gcode.Id, AssignedPrinterId = printerId };
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetGcodeFileAsync(gcode.Id, It.IsAny<CancellationToken>())).ReturnsAsync(gcode);
        _mockDataService.Setup(d => d.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(1);
        _mockRepo.Setup(r => r.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("save failed"));
        JobQueueService service = CoverageService(broadcaster.Object);

        Func<Task> act = () => service.AddJobToQueueAsync(request, null, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AddJobToQueueAsync_AssignedJob_CapturesSnapshotAndDispatchLogInSingleSave()
    {
        DateTimeOffset now = new(2031, 4, 5, 6, 7, 8, TimeSpan.Zero);
        Guid printerId = Guid.NewGuid();
        GcodeFile gcode = new() { Id = Guid.NewGuid(), Name = "part.gcode", FileName = "part.gcode" };
        QueuePrintJobDto request = new() { GcodeFileId = gcode.Id, AssignedPrinterId = printerId };
        var snapshots = new Mock<IPartOutputSnapshotService>(MockBehavior.Strict);
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(value => value.GetGcodeFileAsync(gcode.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcode);
        _mockDataService.Setup(value => value.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(value => value.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Printer { Id = printerId, Name = "printer" }]);
        _mockRepo.Setup(value => value.AddWithoutSaveAsync(
                It.Is<PrintJob>(job => job.AssignedPrinterId == printerId),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        snapshots.Setup(value => value.CaptureJobSnapshotIfAbsentAsync(
                It.Is<PrintJob>(job => job.DispatchedAt != null),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockRepo.Setup(value => value.AddDispatchLog(
            It.Is<DispatchLog>(log =>
                log.PrintJobId != Guid.Empty
                && log.PrinterId == printerId
                && log.CreatedAtUtc == now.UtcDateTime
                && log.CreatedDate == now
                && log.UpdatedDate == now
                && log.DispatchedAt == now
                && log.Action == Farm.Infrastructure.Services.Queue.Dispatch.DispatchAction.Dispatched)));
        _mockRepo.Setup(value => value.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        broadcaster.Setup(value => value.BroadcastPrinterChangedAsync(
                printerId,
                FilamentCoverageChangeReasons.JobAssignment,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            coverageBroadcaster: broadcaster.Object,
            partOutputSnapshotService: snapshots.Object,
            timeProvider: Mock.Of<TimeProvider>(clock => clock.GetUtcNow() == now));

        _ = await service.AddJobToQueueAsync(request, Guid.NewGuid(), CancellationToken.None);

        _mockRepo.VerifyAll();
        snapshots.VerifyAll();
        broadcaster.VerifyAll();
    }

    [Fact]
    public async Task UpdateJobAsync_FirstAssignment_CapturesSnapshotAndDispatchLog()
    {
        Guid printerId = Guid.NewGuid();
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        var snapshots = new Mock<IPartOutputSnapshotService>(MockBehavior.Strict);
        _mockDataService.SetupSequence(value => value.GetPrintJobByIdAsync(
                job.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(job)
            .ReturnsAsync(job);
        _mockDataService.Setup(value => value.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Printer { Id = printerId, Name = "printer" }]);
        snapshots.Setup(value => value.CaptureJobSnapshotIfAbsentAsync(
                job,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _mockRepo.Setup(value => value.AddDispatchLog(
            It.Is<DispatchLog>(log => log.PrintJobId == job.Id && log.PrinterId == printerId)));
        _mockRepo.Setup(value => value.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var service = new JobQueueService(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            partOutputSnapshotService: snapshots.Object);

        JobQueuePrintJobDto? result = await service.UpdateJobAsync(
            job.Id,
            new UpdatePrintJobStatusDto
            {
                AssignedPrinterId = printerId,
                IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            },
            CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(printerId, job.AssignedPrinterId);
        Assert.NotNull(job.DispatchedAt);
        snapshots.VerifyAll();
        _mockRepo.VerifyAll();
    }

    [Fact]
    public async Task RemoveJobAsync_AssignedJob_UsesCapturedPrinterAfterPersistence()
    {
        Guid printerId = Guid.NewGuid();
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        job.AssignedPrinterId = printerId;
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(job);
        _mockRepo.Setup(r => r.RemoveAsync(job, It.IsAny<CancellationToken>()))
            .Callback(() => job.AssignedPrinterId = null)
            .Returns(Task.CompletedTask);
        broadcaster.Setup(b => b.BroadcastPrinterChangedAsync(
                printerId,
                FilamentCoverageChangeReasons.QueueChanged,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        JobQueueService service = CoverageService(broadcaster.Object);

        bool removed = await service.RemoveJobAsync(job.Id, CancellationToken.None);

        removed.Should().BeTrue();
        broadcaster.VerifyAll();
    }

    [Fact]
    public async Task RemoveJobAsync_PersistenceFails_DoesNotBroadcastCoverage()
    {
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        job.AssignedPrinterId = Guid.NewGuid();
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(job);
        _mockRepo.Setup(r => r.RemoveAsync(job, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("save failed"));
        JobQueueService service = CoverageService(broadcaster.Object);

        Func<Task> act = () => service.RemoveJobAsync(job.Id, CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpdateJobAsync_AssignmentAndStatusChange_BroadcastsOldAndNewOnce()
    {
        Guid oldPrinterId = Guid.NewGuid();
        Guid newPrinterId = Guid.NewGuid();
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        job.AssignedPrinterId = oldPrinterId;
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(job);
        _mockDataService.Setup(d => d.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new Printer { Id = newPrinterId, Name = "new" }]);
        _mockRepo.Setup(r => r.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        broadcaster.Setup(b => b.BroadcastPrinterChangedAsync(
                It.IsAny<Guid>(),
                FilamentCoverageChangeReasons.JobAssignment,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        JobQueueService service = CoverageService(broadcaster.Object);

        _ = await service.UpdateJobAsync(
            job.Id,
            new UpdatePrintJobStatusDto
            {
                AssignedPrinterId = newPrinterId,
                Status = PrintJobStatus.Cancelled,
                IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            },
            CancellationToken.None);

        broadcaster.Verify(b => b.BroadcastPrinterChangedAsync(
            oldPrinterId,
            FilamentCoverageChangeReasons.JobAssignment,
            It.IsAny<CancellationToken>()), Times.Once);
        broadcaster.Verify(b => b.BroadcastPrinterChangedAsync(
            newPrinterId,
            FilamentCoverageChangeReasons.JobAssignment,
            It.IsAny<CancellationToken>()), Times.Once);
        broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpdateJobAsync_StatusOnly_BroadcastsQueueChangedOnceForSamePrinter()
    {
        Guid printerId = Guid.NewGuid();
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        job.AssignedPrinterId = printerId;
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(job);
        _mockRepo.Setup(r => r.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        broadcaster.Setup(b => b.BroadcastPrinterChangedAsync(
                printerId,
                FilamentCoverageChangeReasons.QueueChanged,
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        JobQueueService service = CoverageService(broadcaster.Object);

        _ = await service.UpdateJobAsync(
            job.Id,
            new UpdatePrintJobStatusDto
            {
                Status = PrintJobStatus.Cancelled,
                IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            },
            CancellationToken.None);

        broadcaster.VerifyAll();
    }

    [Fact]
    public async Task UpdateJobAsync_PriorityOnly_DoesNotBroadcastCoverage()
    {
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        job.AssignedPrinterId = Guid.NewGuid();
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(job);
        _mockRepo.Setup(r => r.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        JobQueueService service = CoverageService(broadcaster.Object);

        _ = await service.UpdateJobAsync(
            job.Id,
            new UpdatePrintJobStatusDto
            {
                Priority = PrintJobPriority.High,
                IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            },
            CancellationToken.None);

        broadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task UpdateJobAsync_PersistenceFails_DoesNotBroadcastCoverage()
    {
        PrintJob job = new PrintJobBuilder().AsQueued().Build();
        job.AssignedPrinterId = Guid.NewGuid();
        Mock<IFilamentCoverageBroadcaster> broadcaster = new(MockBehavior.Strict);
        _mockDataService.Setup(d => d.GetPrintJobByIdAsync(job.Id, It.IsAny<CancellationToken>())).ReturnsAsync(job);
        _mockRepo.Setup(r => r.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("save failed"));
        JobQueueService service = CoverageService(broadcaster.Object);

        Func<Task> act = () => service.UpdateJobAsync(
            job.Id,
            new UpdatePrintJobStatusDto
            {
                Status = PrintJobStatus.Cancelled,
                IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateException>();
        broadcaster.VerifyNoOtherCalls();
    }

    private JobQueueService CoverageService(IFilamentCoverageBroadcaster broadcaster)
        => new(
            _mockRepo.Object,
            _mockDataService.Object,
            _mockLogger.Object,
            coverageBroadcaster: broadcaster);

    #endregion

    #region Per-Tool Requirement Population (issue #710)

    [Fact]
    public async Task AddJobToQueueAsync_PopulatesPerToolRequirementsFromGcode()
    {
        // Regression for issue #710: enqueue through the real production entry
        // service (JobQueueService, used by JobQueueController /
        // OctoPrintCompatController / SlicePrintBridge / PrintProjectService /
        // PrintApprovalService) must project per-tool material metadata onto the
        // created PrintJob so guided-swap validation has ground truth.
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "multi.gcode",
            FileName = "multi.gcode",
            FilamentPerExtruderType = System.Text.Json.JsonSerializer.Serialize(new[] { "PLA", "PETG", "TPU" }),
            FilamentPerExtruderWeightG = System.Text.Json.JsonSerializer.Serialize(new[] { 10.0, 5.5, 1.25 }),
            FilamentPerExtruderColorHex = System.Text.Json.JsonSerializer.Serialize(new[] { "#000000", "#FFFFFF", "#FF0000" }),
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Normal,
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        PrintJob? captured = null;
        _mockRepo.Setup(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()))
            .Callback<PrintJob, CancellationToken>((j, _) => captured = j)
            .Returns(Task.CompletedTask);

        _ = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.RequiredMaterialsPerTool.Should().NotBeNull();
        captured.RequiredMaterialsPerTool!.Select(r => r.Tool).Should().Equal(0, 1, 2);
        captured.RequiredMaterialsPerTool!.Select(r => r.MaterialType).Should().Equal("PLA", "PETG", "TPU");
        captured.RequiredMaterialsPerTool!.Select(r => r.EstimatedGrams).Should().Equal(10.0, 5.5, 1.25);
    }

    [Fact]
    public async Task AddJobToQueueAsync_FallsBackToGcodeMaterial_WhenRequestOmitsRequiredMaterialType()
    {
        // Regression for issue #710: the persisted RequiredMaterialType must be the
        // *effective* scalar (i.e. the value that guided validation and downstream
        // legacy consumers actually see), not the raw pre-fallback request value.
        var printerId = Guid.NewGuid();
        var gcodeFile = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "petg.gcode",
            FileName = "petg.gcode",
            RequiredMaterial = "PETG",
        };
        Printer printer = new PrinterBuilder().WithId(printerId).AsOnlineAndReady().Build();
        var request = new QueuePrintJobDto
        {
            GcodeFileId = gcodeFile.Id,
            AssignedPrinterId = printerId,
            Priority = PrintJobPriority.Normal,
            RequiredMaterialType = null,
        };

        _mockDataService.Setup(x => x.GetGcodeFileAsync(request.GcodeFileId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(gcodeFile);
        _mockDataService.Setup(x => x.GetNextQueuePositionAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _mockDataService.Setup(x => x.GetAvailablePrintersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<Printer> { printer });

        PrintJob? captured = null;
        _mockRepo.Setup(x => x.AddAsync(It.IsAny<PrintJob>(), It.IsAny<CancellationToken>()))
            .Callback<PrintJob, CancellationToken>((j, _) => captured = j)
            .Returns(Task.CompletedTask);

        _ = await _sut.AddJobToQueueAsync(request, null, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.RequiredMaterialType.Should().Be("PETG");
    }

    #endregion
}
