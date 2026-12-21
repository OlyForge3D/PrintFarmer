using System.Security.Claims;
using System.Text.Json;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Modules.Calibration.Services.Calibration;
using Farm.Modules.Gcode.Services.Gcode;
using Farm.Modules.Gcode.Services.Gcode.Safety;
using Farm.Modules.PrintQueue.Controllers;
using Farm.Modules.PrintQueue.Controllers.Requests;
using Farm.Modules.PrintQueue.Controllers.Responses;
using Farm.Slicer.Module.Data.Repositories;
using Farm.Slicer.Module.Domain;
using Farm.Web.Api.Services.Gcode.Safety;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Modules.PrintQueue.Tests.Controllers;

/// <summary>
/// Unit tests for <see cref="SlicePrintBridgeController"/>.
/// Tests the send-to-printer bridge between slicer artifact storage and printer backends.
/// </summary>
public sealed class SlicePrintBridgeControllerTests : IDisposable
{
    private static readonly Guid TestUserId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private readonly Mock<ISliceJobRepository> _jobRepoMock = new();
    private readonly Mock<ISliceArtifactLibraryService> _libraryMock = new();
    private readonly Mock<IGcodeFilesService> _gcodeFilesMock = new();
    private readonly Mock<IPrintersService> _printersMock = new();
    private readonly Mock<ILogger<SlicePrintBridgeController>> _loggerMock = new();
    private readonly Mock<IDispatchClaimService> _dispatchClaimMock = new();
    private readonly Mock<IGcodeSafetyValidator> _safetyValidatorMock = new();
    private readonly SlicePrintBridgeController _controller;
    private readonly string _tempDir;

    public SlicePrintBridgeControllerTests()
    {
        // Dedicated tests below exercise the real nonempty-input validator.
        _safetyValidatorMock
            .Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Returns(GcodeSafetyResult.Success(new GcodeSafetyReport(
                GcodeSafetyCheckpoint.BeforeSendToPrinter,
                "test-sha256",
                1,
                DateTime.UtcNow)));

        // The slice→print bridge is a START PATH and must acquire the shared dispatch
        // claim before touching an adapter (issue #900, defect 5). The stub grants the
        // claim so the test exercises the adapter orchestration that follows it.
        _dispatchClaimMock
            .Setup(s => s.AcquireAdHocClaimAsync(
                It.IsAny<AdHocDispatchClaimRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => DispatchClaimResult.Ok(new QueueDispatchAttempt
            {
                Id = Guid.NewGuid(),
                PrinterId = Guid.NewGuid(),
                BackendCommandId = "test-command",
                BackendFileName = "model.gcode",
            }));
        _dispatchClaimMock
            .Setup(s => s.RecordBackendCallStartedAsync(
                It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _dispatchClaimMock
            .Setup(s => s.RecordBackendAcceptedAsync(
                It.IsAny<Guid>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _dispatchClaimMock
            .Setup(s => s.ReleaseClaimOnKnownFailureAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _dispatchClaimMock
            .Setup(s => s.ReleaseClaimOnBackendRejectionAsync(
                It.IsAny<Guid>(),
                It.IsAny<UploadAndPrintStage>(),
                It.IsAny<UploadAndPrintFailureReason>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _dispatchClaimMock
            .Setup(s => s.RecordUnknownOutcomeAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _controller = new SlicePrintBridgeController(
            _printersMock.Object,
            _loggerMock.Object,
            _safetyValidatorMock.Object,
            _jobRepoMock.Object,
            sliceArtifactLibraryService: _libraryMock.Object,
            gcodeFilesService: _gcodeFilesMock.Object,
            dispatchClaimService: _dispatchClaimMock.Object);

        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, TestUserId.ToString()) };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };

        _tempDir = Path.Join(Path.GetTempPath(), $"slice_bridge_test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void PrintRequestContracts_SerializeOptionalArtifactIdInCamelCase()
    {
        Guid artifactId = Guid.NewGuid();
        using JsonDocument send = JsonDocument.Parse(JsonSerializer.Serialize(
            new SendToPrinterRequest { PrinterId = Guid.NewGuid(), ArtifactId = artifactId },
            JsonSerializerOptions.Web));
        using JsonDocument queue = JsonDocument.Parse(JsonSerializer.Serialize(
            new AddSliceToQueueRequest { ArtifactId = artifactId },
            JsonSerializerOptions.Web));

        send.RootElement.GetProperty("artifactId").GetGuid().Should().Be(artifactId);
        queue.RootElement.GetProperty("artifactId").GetGuid().Should().Be(artifactId);
    }

    // =========================================================================
    // Slicer disabled (503)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_SlicerDisabled_Returns503()
    {
        // Arrange: controller without slicer services (simulating disabled slicer)
        var controller = new SlicePrintBridgeController(
            _printersMock.Object,
            _loggerMock.Object,
            _safetyValidatorMock.Object,
            jobRepository: null,
            sliceArtifactLibraryService: null,
            gcodeFilesService: null);

        var request = new SendToPrinterRequest { PrinterId = Guid.NewGuid() };

        // Act
        IActionResult result = await controller.SendToPrinterAsync(Guid.NewGuid(), request, CancellationToken.None);

        // Assert
        var statusResult = result.Should().BeOfType<ObjectResult>().Subject;
        statusResult.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    // =========================================================================
    // Job not found (404)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_JobNotFound_Returns404()
    {
        Guid jobId = Guid.NewGuid();
        _jobRepoMock
            .Setup(r => r.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((SliceJob?)null);

        var request = new SendToPrinterRequest { PrinterId = Guid.NewGuid() };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var notFound = result.Should().BeOfType<NotFoundObjectResult>().Subject;
        notFound.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_CalibrationSlice_Returns422WithoutBackendEffect(bool startPrint)
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        SliceJob calibrationJob = CreateJob(jobId, SliceJobStatus.Completed);
        calibrationJob.CalibrationProjectId = Guid.NewGuid();
        calibrationJob.CalibrationAttemptId = Guid.NewGuid();

        _jobRepoMock
            .Setup(r => r.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(calibrationJob);

        IActionResult result = await _controller.SendToPrinterAsync(
            jobId,
            new SendToPrinterRequest { PrinterId = printerId, StartPrint = startPrint },
            CancellationToken.None);

        result.Should().BeOfType<UnprocessableEntityObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        _libraryMock.Verify(
            service => service.PromoteAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid?>(),
                It.IsAny<CalibrationActor>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _dispatchClaimMock.Verify(
            c => c.AcquireAdHocClaimAsync(
                It.IsAny<AdHocDispatchClaimRequest>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _printersMock.Verify(
            p => p.UploadAndStartPrintAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // =========================================================================
    // Job not completed (400)
    // =========================================================================

    [Theory]
    [InlineData(SliceJobStatus.Queued)]
    [InlineData(SliceJobStatus.Processing)]
    [InlineData(SliceJobStatus.Failed)]
    [InlineData(SliceJobStatus.Cancelled)]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_JobNotCompleted_Returns400(string status)
    {
        Guid jobId = Guid.NewGuid();
        _jobRepoMock
            .Setup(r => r.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateJob(jobId, status));

        var request = new SendToPrinterRequest { PrinterId = Guid.NewGuid() };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequest.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    // =========================================================================
    // No promotable gcode artifact
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_NoGcodeArtifact_Returns404()
    {
        Guid jobId = Guid.NewGuid();
        _jobRepoMock
            .Setup(r => r.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateJob(jobId, SliceJobStatus.Completed));

        Guid printerId = Guid.NewGuid();
        SetupPrinterExists(printerId);
        SetupPromotionFailure(jobId, StatusCodes.Status404NotFound, "source_artifact_not_found");
        var request = new SendToPrinterRequest { PrinterId = printerId };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_EmptyArtifactList_Returns404()
    {
        Guid jobId = Guid.NewGuid();
        _jobRepoMock
            .Setup(r => r.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateJob(jobId, SliceJobStatus.Completed));

        Guid printerId = Guid.NewGuid();
        SetupPrinterExists(printerId);
        SetupPromotionFailure(jobId, StatusCodes.Status404NotFound, "source_artifact_not_found");
        var request = new SendToPrinterRequest { PrinterId = printerId };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    // =========================================================================
    // Printer not found (404)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_PrinterNotFound_Returns404()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Printer?)null);

        var request = new SendToPrinterRequest { PrinterId = printerId };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var notFound = result.Should().BeOfType<NotFoundObjectResult>().Subject;
        notFound.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    // =========================================================================
    // Durable library file missing (503)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_DurableFileMissing_Returns503()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);

        _gcodeFilesMock
            .Setup(service => service.ReadFileBytesAsync(gcode.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((byte[]?)null);

        var request = new SendToPrinterRequest { PrinterId = printerId };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);
    }

    // =========================================================================
    // Happy path: upload only (200)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_UploadOnly_Returns200()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SendToPrinterResponse>().Subject;
        response.JobId.Should().Be(jobId);
        response.PrinterId.Should().Be(printerId);
        response.FileName.Should().Be("model.gcode");
        response.PrintStarted.Should().BeFalse();
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_DurableReplayAfterArtifactCleanup_UsesExistingFile()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact durableGcode = CreateArtifact(jobId, "gcode", "saved-model.gcode");
        SetupCompletedJobWithGcode(
            jobId,
            durableGcode,
            createdNew: false,
            requestedArtifactId: durableGcode.Id);
        SetupPrinterExists(printerId);
        _gcodeFilesMock
            .Setup(service => service.ReadFileBytesAsync(
                durableGcode.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(System.Text.Encoding.UTF8.GetBytes("; durable replay\nG28\n"));
        _printersMock
            .Setup(service => service.UploadGcodeAsync(
                printerId,
                durableGcode.FileName,
                It.IsAny<Stream>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(
            jobId,
            new SendToPrinterRequest
            {
                PrinterId = printerId,
                StartPrint = false,
                ArtifactId = durableGcode.Id,
            },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();
        _libraryMock.Verify(service => service.PromoteAsync(
            jobId,
            durableGcode.Id,
            It.IsAny<CalibrationActor>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _gcodeFilesMock.Verify(service => service.ReadFileBytesAsync(
            durableGcode.Id,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_MultipleOutputsWithoutArtifactId_ReturnsSelectionRequired()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        _jobRepoMock
            .Setup(repository => repository.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateJob(jobId, SliceJobStatus.Completed));
        SetupPrinterExists(printerId);
        _libraryMock
            .Setup(service => service.PromoteAsync(
                jobId,
                null,
                It.IsAny<CalibrationActor>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CalibrationApiResult<SliceArtifactLibraryResult>.Failure(
                StatusCodes.Status409Conflict,
                "source_artifact_required"));

        IActionResult result = await _controller.SendToPrinterAsync(
            jobId,
            new SendToPrinterRequest { PrinterId = printerId },
            CancellationToken.None);

        result.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        _gcodeFilesMock.Verify(service => service.ReadFileBytesAsync(
            It.IsAny<Guid>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // =========================================================================
    // Happy path: upload and start print (200)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_UploadAndStartPrint_Returns200()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.UploadAndStartPrintAsync(
                printerId, gcode.FileName, It.IsAny<Stream>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UploadAndPrintResult.Ok());

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = true };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var response = ok.Value.Should().BeOfType<SendToPrinterResponse>().Subject;
        response.JobId.Should().Be(jobId);
        response.PrinterId.Should().Be(printerId);
        response.FileName.Should().Be("model.gcode");
        response.PrintStarted.Should().BeTrue();
    }

    // =========================================================================
    // G-code safety gate: previously skipped, now invoked before send-to-printer
    // =========================================================================

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_SafetyValidatorRejects_Returns400AndDoesNotUpload(bool startPrint)
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);

        _safetyValidatorMock
            .Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Returns(GcodeSafetyResult.Failure<GcodeSafetyReport>(
                GcodeSafetyProblemCodes.Malformed,
                "gcode",
                "The g-code program is empty."));

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = startPrint };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        badRequest.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _printersMock.Verify(
            p => p.UploadAndStartPrintAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_SafetyValidatorAccepts_RecordsCheckpointWithoutMachineLimits()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Guid toolheadId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                MaxBedTemp = 120,
                MaxAcceleration = 5000,
                Toolheads = new List<Toolhead>
                {
                    new()
                    {
                        Id = toolheadId,
                        PrinterId = printerId,
                        IsPrimary = true,
                        NozzleMaxTemperature = 280,
                        HotendMaxTemperature = 300,
                        IsDirectDrive = true,
                    },
                },
            });

        _printersMock
            .Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        GcodeSafetyRequest? capturedRequest = null;
        _safetyValidatorMock
            .Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Callback<GcodeSafetyRequest>(r => capturedRequest = r)
            .Returns(GcodeSafetyResult.Success(new GcodeSafetyReport(
                GcodeSafetyCheckpoint.BeforeSendToPrinter, "test-sha256", 3, DateTime.UtcNow)));

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        _ = result.Should().BeOfType<OkObjectResult>();

        capturedRequest.Should().NotBeNull();
        capturedRequest!.Checkpoint.Should().Be(GcodeSafetyCheckpoint.BeforeSendToPrinter);
        capturedRequest.Gcode.Should().Be(await File.ReadAllTextAsync(filePath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_RealValidatorAcceptsCommandContent_BeforeEitherBackendPath(
        bool startPrint, bool hostCommand)
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");
        string program = "; OrcaSlicer api_key https://example.invalid C:\\profiles\\printer.json\n" +
            "PRINT_START\nG90\nM83\nG1 X10 Y10 E1 F1500 ; RUN_SHELL_COMMAND metadata\n" +
            (hostCommand ? "RUN_SHELL_COMMAND CMD=example\nM104 S999\nG1 X999 Y999 Z999 F999999\n" : string.Empty) + "PRINT_END";
        await File.WriteAllTextAsync(filePath, program);
        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);
        _safetyValidatorMock.Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Returns((GcodeSafetyRequest request) => new GcodeSafetyValidator().Validate(request));
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _printersMock.Setup(p => p.UploadAndStartPrintAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<IProgress<UploadAndPrintStage>?>(),
            It.IsAny<CancellationToken>())).ReturnsAsync(UploadAndPrintResult.Ok());

        IActionResult result = await _controller.SendToPrinterAsync(jobId,
            new SendToPrinterRequest { PrinterId = printerId, StartPrint = startPrint },
            CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _printersMock.Verify(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            !startPrint ? Times.Once() : Times.Never());
        _printersMock.Verify(p => p.UploadAndStartPrintAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()),
            startPrint ? Times.Once() : Times.Never());
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_ConfiguredGeometry_DoesNotConstrainCommandContent()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");
        await File.WriteAllTextAsync(filePath, "G90\nG1 X2 Y2\nG1 X999 Y999 Z999\n");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                PrintablePolygonJson = "[{\"x\":0,\"y\":0},{\"x\":200,\"y\":0},{\"x\":200,\"y\":200},{\"x\":0,\"y\":200}]",
                ExcludedRegionsJson = "[{\"name\":\"clip\",\"polygon\":[{\"x\":0,\"y\":0},{\"x\":10,\"y\":0},{\"x\":10,\"y\":10}]}]",
            });

        _printersMock
            .Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        GcodeSafetyRequest? capturedRequest = null;
        _safetyValidatorMock
            .Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Callback<GcodeSafetyRequest>(r => capturedRequest = r)
            .Returns((GcodeSafetyRequest r) => new GcodeSafetyValidator().Validate(r));

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        _ = result.Should().BeOfType<OkObjectResult>();
        capturedRequest.Should().NotBeNull();
        capturedRequest!.Gcode.Should().Be(await File.ReadAllTextAsync(filePath));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_RealValidatorRejectsEmptyContent_WithoutBackendEffect(
        bool startPrint, bool bomOnly)
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = Path.Join(_tempDir, "model.gcode");
        await File.WriteAllBytesAsync(filePath, bomOnly ? [0xEF, 0xBB, 0xBF] : []);
        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);
        _safetyValidatorMock.Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Returns((GcodeSafetyRequest r) => new GcodeSafetyValidator().Validate(r));

        IActionResult result = await _controller.SendToPrinterAsync(jobId,
            new SendToPrinterRequest { PrinterId = printerId, StartPrint = startPrint },
            CancellationToken.None);

        result.Should().BeOfType<BadRequestObjectResult>();
        _printersMock.Verify(p => p.UploadGcodeAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _printersMock.Verify(p => p.UploadAndStartPrintAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(),
            It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()), Times.Never);
        _dispatchClaimMock.Verify(c => c.AcquireAdHocClaimAsync(
            It.IsAny<AdHocDispatchClaimRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_PrinterWithNonFiniteBuildVolume_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                MaxBuildVolumeX = double.PositiveInfinity,
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_MalformedPrintablePolygonJson_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                PrintablePolygonJson = "not-json",
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_PrintablePolygonWithFewerThanThreePoints_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                PrintablePolygonJson = "[{\"x\":0,\"y\":0},{\"x\":10,\"y\":0}]",
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_ExcludedRegionWithFewerThanThreePoints_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                ExcludedRegionsJson = "[{\"name\":\"clip\",\"polygon\":[{\"x\":0,\"y\":0},{\"x\":10,\"y\":0}]}]",
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_ExcludedRegionWithNullPolygon_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                ExcludedRegionsJson = "[{\"name\":\"clip\",\"polygon\":null}]",
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_PrintablePolygonWithNonFiniteCoordinate_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                PrintablePolygonJson = "[{\"x\":1e309,\"y\":0},{\"x\":10,\"y\":0},{\"x\":10,\"y\":10}]",
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_ExcludedRegionWithNonFiniteCoordinate_DoesNotBlockUpload()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer
            {
                Id = printerId,
                Name = "Test Printer",
                ExcludedRegionsJson =
                    "[{\"name\":\"clip\",\"polygon\":[{\"x\":1e309,\"y\":0},{\"x\":10,\"y\":0},{\"x\":10,\"y\":10}]}]",
            });

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };
        _printersMock.Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName,
            It.IsAny<Stream>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        result.Should().BeOfType<OkObjectResult>();

        _safetyValidatorMock.Verify(v => v.Validate(It.IsAny<GcodeSafetyRequest>()), Times.Once);
        _printersMock.Verify(
            p => p.UploadGcodeAsync(
                It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_GcodeWithLeadingBom_StripsBomBeforeValidationButUploadsRawBytes()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = Path.Join(_tempDir, "model.gcode");

        // Validation reads decoded text; upload must retain the original BOM bytes.
        byte[] utf8Bom = [0xEF, 0xBB, 0xBF];
        byte[] body = System.Text.Encoding.UTF8.GetBytes("G28\nG1 X10 Y10 Z0.2 F1500\n");
        File.WriteAllBytes(filePath, [.. utf8Bom, .. body]);

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);

        string? capturedGcodeText = null;
        _safetyValidatorMock
            .Setup(v => v.Validate(It.IsAny<GcodeSafetyRequest>()))
            .Callback<GcodeSafetyRequest>(r => capturedGcodeText = r.Gcode)
            .Returns(GcodeSafetyResult.Success(new GcodeSafetyReport(
                GcodeSafetyCheckpoint.BeforeSendToPrinter, "test-sha256", 2, DateTime.UtcNow)));

        byte[]? capturedUploadBytes = null;
        _printersMock
            .Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, string, Stream, CancellationToken>((_, _, stream, _) =>
            {
                using var buffer = new MemoryStream();
                stream.CopyTo(buffer);
                capturedUploadBytes = buffer.ToArray();
            })
            .ReturnsAsync(true);

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        _ = result.Should().BeOfType<OkObjectResult>();

        // Preserve the decoded-text contract, including empty detection for BOM-only files.
        capturedGcodeText.Should().NotBeNull();
        capturedGcodeText.Should().NotStartWith("\uFEFF");
        capturedGcodeText.Should().StartWith("G28");

        // The bytes actually uploaded must be byte-for-byte identical to the file on disk
        // (BOM included) - stripping is a validation-only concern and must never alter what is
        // sent to the printer.
        capturedUploadBytes.Should().NotBeNull();
        byte[] expectedBytes = await File.ReadAllBytesAsync(filePath);
        capturedUploadBytes.Should().Equal(expectedBytes);
    }

    // =========================================================================
    // Upload fails (502)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_UploadFails_Returns502()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.UploadGcodeAsync(printerId, gcode.FileName, It.IsAny<Stream>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = false };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var statusResult = result.Should().BeOfType<ObjectResult>().Subject;
        statusResult.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
    }

    // =========================================================================
    // Upload-and-print fails (502)
    // =========================================================================

    [Fact]
    [Trait("Category", "SlicePrintBridge")]
    public async Task SendToPrinter_UploadAndPrintFails_Returns502()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Artifact gcode = CreateArtifact(jobId, "gcode", "model.gcode");
        string filePath = CreateTempGcodeFile("model.gcode");

        SetupCompletedJobWithGcode(jobId, gcode);
        SetupPrinterExists(printerId);
        SetupArtifactPath(gcode, filePath);

        _printersMock
            .Setup(p => p.UploadAndStartPrintAsync(
                printerId, gcode.FileName, It.IsAny<Stream>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(UploadAndPrintResult.Fail(UploadAndPrintStage.Uploading, "Connection refused"));

        var request = new SendToPrinterRequest { PrinterId = printerId, StartPrint = true };

        IActionResult result = await _controller.SendToPrinterAsync(jobId, request, CancellationToken.None);

        var statusResult = result.Should().BeOfType<ObjectResult>().Subject;
        statusResult.StatusCode.Should().Be(StatusCodes.Status502BadGateway);
        string body = System.Text.Json.JsonSerializer.Serialize(statusResult.Value);
        body.Should().NotContain("Connection refused", "backend text is never returned to the caller");
        body.Should().Contain("Upload to the printer failed before the print started.");
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private static SliceJob CreateJob(Guid id, string status) => new()
    {
        Id = id,
        UserId = TestUserId,
        Status = status,
        ModelFileUrl = "test://model.stl",
        ModelFileName = "model.stl",
        QueuedAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    private static Artifact CreateArtifact(Guid jobId, string kind, string fileName) => new()
    {
        Id = Guid.NewGuid(),
        JobId = jobId,
        Kind = kind,
        FileName = fileName,
        RelativePath = $"{jobId}/{fileName}",
        ContentType = kind == "gcode" ? "application/octet-stream" : "image/png",
        SizeBytes = 1024,
        CreatedAt = DateTime.UtcNow
    };

    private void SetupCompletedJobWithGcode(
        Guid jobId,
        Artifact gcodeArtifact,
        bool createdNew = true,
        Guid? requestedArtifactId = null)
    {
        _jobRepoMock
            .Setup(r => r.GetByIdAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(CreateJob(jobId, SliceJobStatus.Completed));

        _libraryMock
            .Setup(service => service.PromoteAsync(
                jobId,
                requestedArtifactId,
                It.IsAny<CalibrationActor>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CalibrationApiResult<SliceArtifactLibraryResult>.Success(
                new SliceArtifactLibraryResult
                {
                    GcodeFileId = gcodeArtifact.Id,
                    Name = gcodeArtifact.FileName,
                    SizeBytes = gcodeArtifact.SizeBytes,
                    CreatedNew = createdNew,
                    Printable = true,
                    SliceJobId = jobId,
                    SourceArtifactId = gcodeArtifact.Id,
                },
                createdNew ? StatusCodes.Status201Created : StatusCodes.Status200OK,
                replayed: !createdNew));

        _gcodeFilesMock
            .Setup(service => service.ReadFileBytesAsync(
                gcodeArtifact.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(System.Text.Encoding.UTF8.GetBytes("; G-code test file\nG28\n"));
    }

    private void SetupPrinterExists(Guid printerId)
    {
        _printersMock
            .Setup(p => p.FindByIdWithIncludesAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer { Id = printerId, Name = "Test Printer" });
    }

    private void SetupArtifactPath(Artifact artifact, string filePath)
    {
        _gcodeFilesMock
            .Setup(service => service.ReadFileBytesAsync(artifact.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => File.Exists(filePath) ? File.ReadAllBytes(filePath) : null);
    }

    private void SetupPromotionFailure(Guid jobId, int statusCode, string code)
    {
        _libraryMock
            .Setup(service => service.PromoteAsync(
                jobId,
                null,
                It.IsAny<CalibrationActor>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CalibrationApiResult<SliceArtifactLibraryResult>.Failure(statusCode, code));
    }

    private string CreateTempGcodeFile(string fileName)
    {
        string path = Path.Join(_tempDir, fileName);
        File.WriteAllText(path, "; G-code test file\nG28\nG1 X10 Y10 Z0.2 F1500\n");
        return path;
    }
}
