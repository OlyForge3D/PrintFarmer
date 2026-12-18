using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.OperatorFeatures;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Telemetry;
using Farm.Modules.PrintQueue.Controllers;
using Farm.Modules.PrintQueue.Controllers.Requests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;

namespace Farm.Modules.PrintQueue.Tests.Controllers;

public class JobQueueControllerTests
{
    private readonly Mock<IJobQueueService> _queueServiceMock;
    private readonly Mock<IPrintJobManagementService> _printJobManagementServiceMock;
    private readonly Mock<ILogger<JobQueueController>> _loggerMock;
    private readonly Mock<IPrintJobCompletionService> _printJobCompletionServiceMock;
    private readonly Mock<IJobDispatchService> _jobDispatchServiceMock;
    private readonly Mock<IBatchDispatchService> _batchDispatchServiceMock;
    private readonly Mock<IBedClearAcknowledgementService> _bedClearAcknowledgementServiceMock;
    private readonly Mock<IPrinterStatusCacheReader> _printerStatusCacheMock;
    private readonly Mock<IPrintFarmerTelemetryService> _telemetryServiceMock;
    private readonly Mock<Farm.Infrastructure.Services.PartsInventory.IPartHarvestService> _partHarvestServiceMock;
    private readonly Mock<IOperatorFeatureGate> _operatorFeatureGateMock;
    private readonly JobQueueController _controller;

    public JobQueueControllerTests()
    {
        _queueServiceMock = new Mock<IJobQueueService>();
        _printJobManagementServiceMock = new Mock<IPrintJobManagementService>();
        _loggerMock = new Mock<ILogger<JobQueueController>>();
        _printJobCompletionServiceMock = new Mock<IPrintJobCompletionService>();
        _jobDispatchServiceMock = new Mock<IJobDispatchService>();
        _batchDispatchServiceMock = new Mock<IBatchDispatchService>();
        _bedClearAcknowledgementServiceMock = new Mock<IBedClearAcknowledgementService>();
        _printerStatusCacheMock = new Mock<IPrinterStatusCacheReader>();
        _telemetryServiceMock = new Mock<IPrintFarmerTelemetryService>();
        _partHarvestServiceMock = new Mock<Farm.Infrastructure.Services.PartsInventory.IPartHarvestService>();
        _operatorFeatureGateMock = new Mock<IOperatorFeatureGate>();
        _operatorFeatureGateMock
            .Setup(gate => gate.IsEnabled(OperatorFeature.PrintedPartsInventory))
            .Returns(true);
        _operatorFeatureGateMock
            .Setup(gate => gate.IsEnabledAsync(OperatorFeature.PrintedPartsInventory, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _controller = new JobQueueController(
            _queueServiceMock.Object,
            _printJobManagementServiceMock.Object,
            _printJobCompletionServiceMock.Object,
            _jobDispatchServiceMock.Object,
            _batchDispatchServiceMock.Object,
            _bedClearAcknowledgementServiceMock.Object,
            _printerStatusCacheMock.Object,
            _telemetryServiceMock.Object,
            _partHarvestServiceMock.Object,
            _operatorFeatureGateMock.Object,
            _loggerMock.Object);

        // Set up authenticated user with valid GUID claim for ACL enforcement
        var userId = Guid.NewGuid();
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) };
        var identity = new ClaimsIdentity(claims, "TestAuth");
        _controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) }
        };
    }

    [Fact]
    public async Task RerunFromHistory_PrinterChanged_ReturnsPreconditionFailureWithoutRetryAsync()
    {
        Guid jobId = Guid.NewGuid();
        string actor = _controller.User.FindFirstValue(ClaimTypes.NameIdentifier)!;
        HistoryRerunIdentity reviewed = new("reviewed-file", "reviewed-printer");
        _printJobManagementServiceMock.Setup(service => service.RerunFromHistoryAsync(
            jobId, actor, reviewed, CancellationToken.None))
            .ThrowsAsync(new QueueRevisionConflictException("The assigned printer changed."));

        IActionResult result = await _controller.RerunFromHistoryAsync(jobId, reviewed, CancellationToken.None);

        Assert.Equal(StatusCodes.Status412PreconditionFailed, Assert.IsType<ObjectResult>(result).StatusCode);
        _printJobManagementServiceMock.Verify(service => service.RerunFromHistoryAsync(
            jobId, actor, reviewed, CancellationToken.None), Times.Once);
        _printJobManagementServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RerunFromHistory_PrinterUnavailable_ReturnsAlertNotPreconditionFailureAsync()
    {
        const string message = "Original printer unavailable. Choose a file in the G-code library to queue a new print.";
        Guid jobId = Guid.NewGuid();
        HistoryRerunIdentity reviewed = new("file", "printer");
        _printJobManagementServiceMock.Setup(service => service.RerunFromHistoryAsync(
            jobId, It.IsAny<string>(), reviewed, CancellationToken.None))
            .ThrowsAsync(new ValidationException(message));

        IActionResult result = await _controller.RerunFromHistoryAsync(jobId, reviewed, CancellationToken.None);

        var body = Assert.IsType<BadRequestObjectResult>(result).Value;
        Assert.Equal(message, System.Text.Json.JsonSerializer.SerializeToElement(body).GetProperty("error").GetString());
    }

    [Fact]
    public async Task RerunFromHistory_MissingActor_RejectsWithoutCallingServiceAsync()
    {
        _controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([], "TestAuth"));
        IActionResult result = await _controller.RerunFromHistoryAsync(
            Guid.NewGuid(), new("file", "printer"), CancellationToken.None);

        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<StatusCodeResult>(result).StatusCode);
        _printJobManagementServiceMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RerunFromHistory_VerifierNotConfigured_DoesNotExposeServerFailureAsClientErrorAsync()
    {
        Guid jobId = Guid.NewGuid();
        HistoryRerunIdentity reviewed = new("file", "printer");
        _printJobManagementServiceMock.Setup(service => service.RerunFromHistoryAsync(
            jobId, It.IsAny<string>(), reviewed, CancellationToken.None))
            .ThrowsAsync(new InvalidOperationException("History rerun verification is unavailable."));

        IActionResult result = await _controller.RerunFromHistoryAsync(jobId, reviewed, CancellationToken.None);

        Assert.Equal(StatusCodes.Status500InternalServerError, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public void Constructor_WithValidDependencies_CreatesInstance()
    {
        // Arrange & Act
        var controller = new JobQueueController(
            _queueServiceMock.Object,
            _printJobManagementServiceMock.Object,
            _printJobCompletionServiceMock.Object,
            _jobDispatchServiceMock.Object,
            _batchDispatchServiceMock.Object,
            _bedClearAcknowledgementServiceMock.Object,
            _printerStatusCacheMock.Object,
            _telemetryServiceMock.Object,
            _partHarvestServiceMock.Object,
            _operatorFeatureGateMock.Object,
            _loggerMock.Object);

        // Assert
        Assert.NotNull(controller);
    }

    [Fact]
    public async Task GetQueueAsync_WithValidQueue_ReturnsOk()
    {
        // Arrange
        var queueOverview = new List<QueueOverviewDto>
        {
            new QueueOverviewDto
            {
                PrinterId = Guid.NewGuid(),
                PrinterName = "Printer1",
                PrinterModel = "Model1",
                IsAvailable = true,
                QueuedJobsCount = 2
            }
        };

        _queueServiceMock
            .Setup(s => s.GetQueueOverviewAsync(It.IsAny<string?>(), It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(queueOverview);

        // Act
        ActionResult<IEnumerable<QueueOverviewDto>> result = await _controller.GetQueueAsync();

        // Assert
        ActionResult<IEnumerable<QueueOverviewDto>> okResult = Assert.IsType<ActionResult<IEnumerable<QueueOverviewDto>>>(result);
        OkObjectResult okValue = Assert.IsType<OkObjectResult>(okResult.Result);
        Assert.Equal(queueOverview, okValue.Value);
    }

    [Fact]
    public async Task GetQueueAsync_WithException_ReturnsProblem()
    {
        // Arrange
        _queueServiceMock
            .Setup(s => s.GetQueueOverviewAsync(It.IsAny<string?>(), It.IsAny<decimal?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Test exception"));

        // Act
        ActionResult<IEnumerable<QueueOverviewDto>> result = await _controller.GetQueueAsync();

        // Assert
        ActionResult<IEnumerable<QueueOverviewDto>> actionResult = Assert.IsType<ActionResult<IEnumerable<QueueOverviewDto>>>(result);
        ObjectResult problemResult = Assert.IsType<ObjectResult>(actionResult.Result);
        Assert.Equal(500, problemResult.StatusCode);
    }

    [Fact]
    public async Task GetChangesAsync_CrossResourceEvent_IsNotReturned()
    {
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        Guid allowedJobId = Guid.NewGuid();
        Guid deniedJobId = Guid.NewGuid();
        QueueDispatchOutbox command = CreateOutboxEvent(allowedJobId, 1);
        command.EventType = BedClearAcknowledgementService.BackendStartCommandEventType;
        command.PayloadJson = """{"actorSubject":"private","acknowledgementKey":"secret"}""";
        db.QueueDispatchOutbox.AddRange(
            command,
            CreateOutboxEvent(allowedJobId, 2),
            CreateOutboxEvent(deniedJobId, 3));
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        authorization
            .Setup(service => service.FilterAccessiblePrinterIdsAsync(
                It.IsAny<ClaimsPrincipal>(),
                It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        authorization
            .Setup(service => service.FilterActorAccessibleJobIdsAsync(
                It.IsAny<string>(),
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(allowedJobId) && ids.Contains(deniedJobId)),
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { allowedJobId });
        JobQueueController controller = CreateController(db, authorization.Object);

        IActionResult result = await controller.GetChangesAsync(
            afterSequence: 0,
            limit: 100,
            CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result);
        object value = Assert.IsAssignableFrom<object>(ok.Value);
        object? eventValue = value.GetType().GetProperty("events")?.GetValue(value);
        List<QueueEventEnvelope> events =
            Assert.IsType<List<QueueEventEnvelope>>(eventValue);
        Assert.Single(events);
        Assert.Equal(allowedJobId, events[0].JobId);
        Assert.Equal(2, events[0].Sequence);
        Assert.DoesNotContain(events, evt =>
            evt.EventType == BedClearAcknowledgementService.BackendStartCommandEventType);
        Assert.Equal(3L, value.GetType().GetProperty("nextSequence")?.GetValue(value));
        Assert.Equal(false, value.GetType().GetProperty("hasMore")?.GetValue(value));
    }

    [Fact]
    public async Task GetChangesAsync_CursorBelowRetentionFloor_ReturnsGoneWithCursorExpired()
    {
        // Simulates a pruned table: the oldest surviving row's sequence is well
        // above the client's stale cursor, proving events in between were pruned.
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        Guid jobId = Guid.NewGuid();
        db.QueueDispatchOutbox.AddRange(
            CreateOutboxEvent(jobId, 50),
            CreateOutboxEvent(jobId, 51));
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        JobQueueController controller = CreateController(db, authorization.Object);

        IActionResult result = await controller.GetChangesAsync(
            afterSequence: 5,
            limit: 100,
            CancellationToken.None);

        ObjectResult gone = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status410Gone, gone.StatusCode);
        object value = Assert.IsAssignableFrom<object>(gone.Value);
        Assert.Equal("cursor_expired", value.GetType().GetProperty("error")?.GetValue(value));
        Assert.Equal(49L, value.GetType().GetProperty("currentSequence")?.GetValue(value));
    }

    [Fact]
    public async Task GetChangesAsync_CursorAtRetentionFloorBoundary_IsNotExpired()
    {
        // afterSequence + 1 == oldest surviving sequence: the client's cursor is
        // exactly at the boundary of what survived pruning, so nothing was lost.
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        Guid jobId = Guid.NewGuid();
        db.QueueDispatchOutbox.Add(CreateOutboxEvent(jobId, 6));
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        authorization
            .Setup(service => service.FilterAccessiblePrinterIdsAsync(
                It.IsAny<ClaimsPrincipal>(),
                It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        authorization
            .Setup(service => service.FilterActorAccessibleJobIdsAsync(
                It.IsAny<string>(),
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(jobId)),
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { jobId });
        JobQueueController controller = CreateController(db, authorization.Object);

        IActionResult result = await controller.GetChangesAsync(
            afterSequence: 5,
            limit: 100,
            CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result);
        object value = Assert.IsAssignableFrom<object>(ok.Value);
        object? eventValue = value.GetType().GetProperty("events")?.GetValue(value);
        List<QueueEventEnvelope> events = Assert.IsType<List<QueueEventEnvelope>>(eventValue);
        Assert.Single(events);
        Assert.Equal(6, events[0].Sequence);
    }

    [Fact]
    public async Task GetChangesAsync_HiddenControlPage_AdvancesWithoutSkippingVisibleEvents()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid jobId = Guid.NewGuid();
        for (int sequence = 1; sequence <= 4; sequence++)
        {
            QueueDispatchOutbox receipt = CreateOutboxEvent(jobId, sequence);
            receipt.EventType = sequence == 4 ? BackendControlCommandConsumerService.HistoryObservationEventType :
                BackendControlCommandConsumerService.ObservationEventType;
            receipt.Status = sequence == 4 ? QueueOutboxEventStatus.Published : QueueOutboxEventStatus.Processing;
            db.QueueDispatchOutbox.Add(receipt);
        }

        db.QueueDispatchOutbox.AddRange(CreateOutboxEvent(jobId, 5), CreateOutboxEvent(jobId, 6));
        await db.SaveChangesAsync();
        Mock<IQueueResourceAuthorizationService> authorization = new();
        authorization.Setup(service => service.FilterActorAccessibleJobIdsAsync(
            It.IsAny<string>(), It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(jobId)),
            PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<Guid> { jobId });
        JobQueueController controller = CreateController(db, authorization.Object);

        long cursor = 0;
        foreach (long expected in new long[] { 4, 5, 6 })
        {
            var ok = Assert.IsType<OkObjectResult>(await controller.GetChangesAsync(cursor, limit: 1, CancellationToken.None));
            object page = Assert.IsAssignableFrom<object>(ok.Value);
            cursor = Assert.IsType<long>(page.GetType().GetProperty("nextSequence")?.GetValue(page));
            Assert.Equal(expected, cursor);
            Assert.Equal(expected < 6, page.GetType().GetProperty("hasMore")?.GetValue(page));
            var events = Assert.IsType<List<QueueEventEnvelope>>(page.GetType().GetProperty("events")?.GetValue(page));
            Assert.Equal(expected == 4 ? Array.Empty<long>() : new[] { expected }, events.Select(e => e.Sequence));
        }
    }

    [Fact]
    public async Task GetChangesAsync_OldestSurvivingRowIsFilteredEventType_IsNotFalselyExpired()
    {
        // Regression test: the oldest surviving row right after the cursor is an
        // internal event type that GetChangesAsync filters out of the response
        // (BackendStartCommandEventType). The expiry check must be derived from the
        // raw (unfiltered) row set, not the filtered candidate list — otherwise a
        // filtered-out row would be invisible to the gap check and produce a false
        // "cursor expired" verdict even though nothing was pruned.
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        Guid jobId = Guid.NewGuid();
        QueueDispatchOutbox filteredEvent = CreateOutboxEvent(jobId, 6);
        filteredEvent.EventType = BedClearAcknowledgementService.BackendStartCommandEventType;
        db.QueueDispatchOutbox.AddRange(filteredEvent, CreateOutboxEvent(jobId, 7));
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        authorization
            .Setup(service => service.FilterAccessiblePrinterIdsAsync(
                It.IsAny<ClaimsPrincipal>(),
                It.IsAny<IReadOnlyCollection<Guid>>(),
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid>());
        authorization
            .Setup(service => service.FilterActorAccessibleJobIdsAsync(
                It.IsAny<string>(),
                It.Is<IReadOnlyCollection<Guid>>(ids => ids.Contains(jobId)),
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { jobId });
        JobQueueController controller = CreateController(db, authorization.Object);

        IActionResult result = await controller.GetChangesAsync(
            afterSequence: 5,
            limit: 100,
            CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result);
        object value = Assert.IsAssignableFrom<object>(ok.Value);
        object? eventValue = value.GetType().GetProperty("events")?.GetValue(value);
        List<QueueEventEnvelope> events = Assert.IsType<List<QueueEventEnvelope>>(eventValue);
        Assert.Single(events);
        Assert.Equal(7, events[0].Sequence);
        Assert.Equal(7L, value.GetType().GetProperty("nextSequence")?.GetValue(value));
    }

    [Fact]
    public async Task GetChangesAsync_EmptyTableAfterFullPrune_ClientCaughtUp_IsNotExpired()
    {
        // The outbox has been fully pruned (empty), but the client's cursor already
        // matches the allocator high-water mark, so it is caught up, not expired.
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        db.OutboxSequenceStates.Add(new OutboxSequenceState { Id = 1, NextSequence = 10 });
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        JobQueueController controller = CreateController(db, authorization.Object);

        IActionResult result = await controller.GetChangesAsync(
            afterSequence: 10,
            limit: 100,
            CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result);
        object value = Assert.IsAssignableFrom<object>(ok.Value);
        object? eventValue = value.GetType().GetProperty("events")?.GetValue(value);
        List<QueueEventEnvelope> events = Assert.IsType<List<QueueEventEnvelope>>(eventValue);
        Assert.Empty(events);
    }

    [Fact]
    public async Task GetChangesAsync_EmptyTableAfterFullPrune_StaleCursor_ReturnsGone()
    {
        // The outbox is empty (fully pruned) but the allocator has moved past the
        // client's stale cursor — events existed and were pruned, so it is expired.
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        db.OutboxSequenceStates.Add(new OutboxSequenceState { Id = 1, NextSequence = 500 });
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        JobQueueController controller = CreateController(db, authorization.Object);

        IActionResult result = await controller.GetChangesAsync(
            afterSequence: 0,
            limit: 100,
            CancellationToken.None);

        ObjectResult gone = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status410Gone, gone.StatusCode);
        object value = Assert.IsAssignableFrom<object>(gone.Value);
        Assert.Equal("cursor_expired", value.GetType().GetProperty("error")?.GetValue(value));
        Assert.Equal(500L, value.GetType().GetProperty("currentSequence")?.GetValue(value));
    }

    [Fact]
    public async Task GetChangeWatermarkAsync_EmptyOutbox_ReturnsZero()
    {
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        Mock<IQueueResourceAuthorizationService> authorization = new();
        JobQueueController controller = CreateController(db, authorization.Object);

        ActionResult<QueueChangeWatermarkDto> result =
            await controller.GetChangeWatermarkAsync(CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        QueueChangeWatermarkDto dto = Assert.IsType<QueueChangeWatermarkDto>(ok.Value);
        Assert.Equal(0, dto.LatestSequence);
    }

    [Fact]
    public async Task GetChangeWatermarkAsync_PopulatedOutbox_ReturnsMaxSequence()
    {
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options;
        await using var db = new AppDbContext(options);
        Guid jobId = Guid.NewGuid();
        db.QueueDispatchOutbox.AddRange(
            CreateOutboxEvent(jobId, 1),
            CreateOutboxEvent(jobId, 5),
            CreateOutboxEvent(jobId, 3));
        await db.SaveChangesAsync();

        Mock<IQueueResourceAuthorizationService> authorization = new();
        JobQueueController controller = CreateController(db, authorization.Object);

        ActionResult<QueueChangeWatermarkDto> result =
            await controller.GetChangeWatermarkAsync(CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        QueueChangeWatermarkDto dto = Assert.IsType<QueueChangeWatermarkDto>(ok.Value);
        Assert.Equal(5, dto.LatestSequence);
    }

    [Fact]
    public async Task GetChangeWatermarkAsync_DbUnavailable_ReturnsServiceUnavailable()
    {
        IActionResult result = await _controller.GetChangeWatermarkAsync(CancellationToken.None) is ActionResult<QueueChangeWatermarkDto> typed
            ? typed.Result!
            : throw new InvalidOperationException("Unexpected result type.");

        ObjectResult response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task DispatchJobAsync_MissingIfMatch_Returns428()
    {
        Guid jobId = Guid.NewGuid();
        _printJobManagementServiceMock
            .Setup(service => service.DispatchJobAsync(
                jobId.ToString(),
                It.IsAny<string>(),
                string.Empty,
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueuePreconditionRequiredException("If-Match is required."));

        IActionResult result = await _controller.DispatchJobAsync(jobId);

        ObjectResult response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status428PreconditionRequired, response.StatusCode);
    }

    [Fact]
    public async Task DispatchJobAsync_StaleIfMatch_Returns412()
    {
        Guid jobId = Guid.NewGuid();
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"c3RhbGU=\"";
        _printJobManagementServiceMock
            .Setup(service => service.DispatchJobAsync(
                jobId.ToString(),
                It.IsAny<string>(),
                "c3RhbGU=",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueueRevisionConflictException("The job changed."));

        IActionResult result = await _controller.DispatchJobAsync(jobId);

        ObjectResult response = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status412PreconditionFailed, response.StatusCode);
    }

    [Fact]
    public async Task DispatchJobAsync_ClaimDenied_Returns400WithTypedDenialBody()
    {
        Guid jobId = Guid.NewGuid();
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"cmV2\"";
        _printJobManagementServiceMock
            .Setup(service => service.DispatchJobAsync(
                jobId.ToString(),
                It.IsAny<string>(),
                "cmV2",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DispatchClaimDeniedException(
                "printer_busy_telemetry",
                "Printer p1 is not in an explicitly idle state per telemetry (observed 'Complete').",
                "Complete"));

        IActionResult result = await _controller.DispatchJobAsync(jobId);

        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(result);
        using System.Text.Json.JsonDocument body = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(badRequest.Value));
        Assert.Equal("printer_busy_telemetry", body.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("Complete", body.RootElement.GetProperty("observedPrinterState").GetString());
        Assert.StartsWith("printer_busy_telemetry ", body.RootElement.GetProperty("error").GetString());
    }

    [Fact]
    public async Task DispatchJobAsync_UntypedInvalidOperation_Returns400WithErrorOnly()
    {
        Guid jobId = Guid.NewGuid();
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"cmV2\"";
        _printJobManagementServiceMock
            .Setup(service => service.DispatchJobAsync(
                jobId.ToString(),
                It.IsAny<string>(),
                "cmV2",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Job has no assigned printer"));

        IActionResult result = await _controller.DispatchJobAsync(jobId);

        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(result);
        using System.Text.Json.JsonDocument body = System.Text.Json.JsonDocument.Parse(
            System.Text.Json.JsonSerializer.Serialize(badRequest.Value));
        Assert.Equal("Job has no assigned printer", body.RootElement.GetProperty("error").GetString());
        Assert.False(body.RootElement.TryGetProperty("errorCode", out _));
    }

    [Fact]
    public async Task SyncOrphanedJobsAsync_AuthenticatedCaller_PassesActorSubject()
    {
        string actorSubject = QueueActorIdentity.Resolve(_controller.User);
        _printJobCompletionServiceMock
            .Setup(service => service.SyncOrphanedPrintingJobsAsync(
                It.IsAny<Func<Guid, PrinterStatusCacheSnapshot?>>(),
                actorSubject,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);

        IActionResult result = await _controller.SyncOrphanedJobsAsync();

        _ = Assert.IsType<OkObjectResult>(result);
        _printJobCompletionServiceMock.Verify(
            service => service.SyncOrphanedPrintingJobsAsync(
                It.IsAny<Func<Guid, PrinterStatusCacheSnapshot?>>(),
                actorSubject,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private JobQueueController CreateController(
        AppDbContext db,
        IQueueResourceAuthorizationService authorization)
    {
        var controller = new JobQueueController(
            _queueServiceMock.Object,
            _printJobManagementServiceMock.Object,
            _printJobCompletionServiceMock.Object,
            _jobDispatchServiceMock.Object,
            _batchDispatchServiceMock.Object,
            _bedClearAcknowledgementServiceMock.Object,
            _printerStatusCacheMock.Object,
            _telemetryServiceMock.Object,
            Mock.Of<Farm.Infrastructure.Services.PartsInventory.IPartHarvestService>(),
            Mock.Of<Farm.Infrastructure.Services.OperatorFeatures.IOperatorFeatureGate>(),
            _loggerMock.Object,
            db,
            authorization);
        controller.ControllerContext = _controller.ControllerContext;
        return controller;
    }

    private static QueueDispatchOutbox CreateOutboxEvent(Guid jobId, long sequence) =>
        new()
        {
            Id = Guid.NewGuid(),
            Sequence = sequence,
            AggregateType = nameof(PrintJob),
            AggregateId = jobId,
            EventType = QueueLifecycleEventWriter.EventTypeJobCompleted,
            SchemaVersion = "1",
            JobStatus = PrintJobStatus.Completed.ToString(),
            JobKind = JobKind.Standard.ToString(),
            PayloadJson = "{}",
            Status = QueueOutboxEventStatus.Pending,
            CreatedAtUtc = DateTime.UtcNow,
        };

    [Fact]
    public async Task MoveQueuedJob_WithValidRequest_ReturnsMovedJobAsync()
    {
        Guid jobId = Guid.NewGuid();
        Guid neighborId = Guid.NewGuid();
        string movedETag = Convert.ToBase64String([1, 2, 3]);
        string neighborETag = Convert.ToBase64String([4, 5, 6]);
        var request = new MoveQueuedJobRequest
        {
            BeforeJobId = neighborId,
            BeforeJobETag = neighborETag,
        };
        var movedJob = new QueuedPrintJobDto { Id = jobId.ToString() };
        _controller.Request.Headers.IfMatch = $"\"{movedETag}\"";
        _printJobManagementServiceMock
            .Setup(service => service.MoveQueuedJobAsync(
                jobId,
                neighborId,
                null,
                movedETag,
                neighborETag,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(movedJob);

        ActionResult<QueuedPrintJobDto> result = await _controller.MoveQueuedJobAsync(jobId, request);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(movedJob, ok.Value);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, true, false)]
    public async Task MoveQueuedJob_WithInvalidNeighborFields_ReturnsBadRequestAsync(
        bool setBefore,
        bool setBeforeETag,
        bool setAfter,
        bool setAfterETag)
    {
        var request = new MoveQueuedJobRequest
        {
            BeforeJobId = setBefore ? Guid.NewGuid() : null,
            BeforeJobETag = setBeforeETag ? Convert.ToBase64String([1, 2, 3]) : null,
            AfterJobId = setAfter ? Guid.NewGuid() : null,
            AfterJobETag = setAfterETag ? Convert.ToBase64String([4, 5, 6]) : null,
        };

        ActionResult<QueuedPrintJobDto> result =
            await _controller.MoveQueuedJobAsync(Guid.NewGuid(), request);

        Assert.IsType<BadRequestObjectResult>(result.Result);
        _printJobManagementServiceMock.Verify(
            service => service.MoveQueuedJobAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MoveQueuedJob_WhenMovedJobIsMissing_ReturnsNotFoundAsync()
    {
        Guid jobId = Guid.NewGuid();
        Guid neighborId = Guid.NewGuid();
        _controller.Request.Headers.IfMatch = $"\"{Convert.ToBase64String([1, 2, 3])}\"";
        _printJobManagementServiceMock
            .Setup(service => service.MoveQueuedJobAsync(
                jobId,
                neighborId,
                null,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new KeyNotFoundException("Moved job not found."));

        ActionResult<QueuedPrintJobDto> result = await _controller.MoveQueuedJobAsync(
            jobId,
            new MoveQueuedJobRequest
            {
                BeforeJobId = neighborId,
                BeforeJobETag = Convert.ToBase64String([4, 5, 6]),
            });

        Assert.IsType<NotFoundObjectResult>(result.Result);
    }

    [Fact]
    public async Task MoveQueuedJob_WhenNeighborNoLongerExists_ReturnsConflictAsync()
    {
        Guid jobId = Guid.NewGuid();
        Guid neighborId = Guid.NewGuid();
        _controller.Request.Headers.IfMatch = $"\"{Convert.ToBase64String([1, 2, 3])}\"";
        _printJobManagementServiceMock
            .Setup(service => service.MoveQueuedJobAsync(
                jobId,
                neighborId,
                null,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueueSemanticConflictException("The neighbour no longer exists."));

        ActionResult<QueuedPrintJobDto> result = await _controller.MoveQueuedJobAsync(
            jobId,
            new MoveQueuedJobRequest
            {
                BeforeJobId = neighborId,
                BeforeJobETag = Convert.ToBase64String([4, 5, 6]),
            });

        Assert.IsType<ConflictObjectResult>(result.Result);
    }

    [Fact]
    public async Task DispatchJob_WhenDispatchIsIndeterminate_ReturnsTypedConflictAsync()
    {
        Guid jobId = Guid.NewGuid();
        Guid printerId = Guid.NewGuid();
        Guid attemptId = Guid.NewGuid();
        _printJobManagementServiceMock
            .Setup(service => service.DispatchJobAsync(
                jobId.ToString(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueueDispatchReconciliationRequiredException(
                jobId,
                printerId,
                "Voron 2.4",
                attemptId));

        IActionResult result = await _controller.DispatchJobAsync(jobId);

        ConflictObjectResult conflict = Assert.IsType<ConflictObjectResult>(result);
        string json = System.Text.Json.JsonSerializer.Serialize(
            conflict.Value,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using System.Text.Json.JsonDocument document = System.Text.Json.JsonDocument.Parse(json);
        System.Text.Json.JsonElement root = document.RootElement;
        Assert.Equal(
            ["error", "detail", "jobId", "printerId", "printerName", "dispatchAttemptId"],
            root.EnumerateObject().Select(property => property.Name).ToArray());
        Assert.Equal("dispatch_reconciliation_required", root.GetProperty("error").GetString());
        Assert.Equal(
            "PrintFarmer can't confirm whether Voron 2.4 started this print. Check Voron 2.4. "
                + "If it isn't printing, release it in the PrintFarmer web app, then cancel the job.",
            root.GetProperty("detail").GetString());
        Assert.Equal(jobId, root.GetProperty("jobId").GetGuid());
        Assert.Equal(printerId, root.GetProperty("printerId").GetGuid());
        Assert.Equal("Voron 2.4", root.GetProperty("printerName").GetString());
        Assert.Equal(attemptId, root.GetProperty("dispatchAttemptId").GetGuid());
    }

    [Fact]
    public async Task MoveQueuedJob_WhenETagIsStale_ReturnsPreconditionFailedWithCurrentETagsAsync()
    {
        Guid jobId = Guid.NewGuid();
        Guid neighborId = Guid.NewGuid();
        string currentJobETag = Convert.ToBase64String([7, 8, 9]);
        string currentNeighborETag = Convert.ToBase64String([10, 11, 12]);
        _controller.Request.Headers.IfMatch = $"\"{Convert.ToBase64String([1, 2, 3])}\"";
        _printJobManagementServiceMock
            .Setup(service => service.MoveQueuedJobAsync(
                jobId,
                neighborId,
                null,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueueRevisionConflictException(
                "The ETag is stale.",
                Convert.FromBase64String(currentJobETag),
                null,
                Convert.FromBase64String(currentNeighborETag)));

        ActionResult<QueuedPrintJobDto> result = await _controller.MoveQueuedJobAsync(
            jobId,
            new MoveQueuedJobRequest
            {
                BeforeJobId = neighborId,
                BeforeJobETag = Convert.ToBase64String([4, 5, 6]),
            });

        ObjectResult preconditionFailed = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status412PreconditionFailed, preconditionFailed.StatusCode);
        Assert.Equal(currentJobETag, preconditionFailed.Value!.GetType().GetProperty("jobETag")!.GetValue(preconditionFailed.Value));
        Assert.Equal(currentNeighborETag, preconditionFailed.Value.GetType().GetProperty("neighborETag")!.GetValue(preconditionFailed.Value));
    }

    [Fact]
    public async Task MoveQueuedJob_WhenIfMatchIsMissing_Returns428Async()
    {
        Guid jobId = Guid.NewGuid();
        Guid neighborId = Guid.NewGuid();
        _printJobManagementServiceMock
            .Setup(service => service.MoveQueuedJobAsync(
                jobId,
                neighborId,
                null,
                string.Empty,
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueuePreconditionRequiredException("If-Match is required."));

        ActionResult<QueuedPrintJobDto> result = await _controller.MoveQueuedJobAsync(
            jobId,
            new MoveQueuedJobRequest
            {
                BeforeJobId = neighborId,
                BeforeJobETag = Convert.ToBase64String([4, 5, 6]),
            });

        ObjectResult preconditionRequired = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status428PreconditionRequired, preconditionRequired.StatusCode);
    }

    [Fact]
    public async Task QueueJobAsync_WithNullRequest_ReturnsBadRequest()
    {
        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.QueueJobAsync(null!);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        Assert.Equal("Request body is required", badRequest.Value);
    }

    [Fact]
    public async Task QueueJobAsync_WithValidRequest_ReturnsCreated()
    {
        // Arrange
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            AssignedPrinterId = Guid.NewGuid(),
            Priority = PrintJobPriority.Normal
        };

        var jobDto = new JobQueuePrintJobDto
        {
            Id = Guid.NewGuid(),
            GcodeFileId = request.GcodeFileId,
            GcodeFileName = "test.gcode",
            AssignedPrinterId = request.AssignedPrinterId,
            Status = PrintJobStatus.Queued,
            Priority = PrintJobPriority.Low,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _queueServiceMock
            .Setup(s => s.AddJobToQueueAsync(request, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(jobDto);

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.QueueJobAsync(request);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        CreatedResult createdResult = Assert.IsType<CreatedResult>(actionResult.Result);
        Assert.Equal(jobDto, createdResult.Value);
        Assert.Contains(jobDto.Id.ToString(), createdResult.Location);
    }

    [Fact]
    public async Task QueueJobAsync_WithRowVersion_SetsETagHeader()
    {
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            AssignedPrinterId = Guid.NewGuid(),
            Priority = PrintJobPriority.Normal,
        };

        var jobDto = new JobQueuePrintJobDto
        {
            Id = Guid.NewGuid(),
            GcodeFileId = request.GcodeFileId,
            GcodeFileName = "test.gcode",
            AssignedPrinterId = request.AssignedPrinterId,
            Status = PrintJobStatus.Queued,
            Priority = PrintJobPriority.Low,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            RowVersion = Convert.ToBase64String([0x01, 0x02, 0x03]),
        };

        _queueServiceMock
            .Setup(s => s.AddJobToQueueAsync(request, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(jobDto);

        _ = await _controller.QueueJobAsync(request);

        Assert.Equal($"\"{jobDto.RowVersion}\"", _controller.Response.Headers.ETag.ToString());
    }

    [Fact]
    public async Task QueueJobAsync_WithIdempotentReplay_ReturnsOk()
    {
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            AssignedPrinterId = Guid.NewGuid(),
            Priority = PrintJobPriority.Normal,
        };

        var jobDto = new JobQueuePrintJobDto
        {
            Id = Guid.NewGuid(),
            GcodeFileId = request.GcodeFileId,
            GcodeFileName = "test.gcode",
            AssignedPrinterId = request.AssignedPrinterId,
            Status = PrintJobStatus.Queued,
            Priority = PrintJobPriority.Low,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            IsIdempotentReplay = true,
        };

        _queueServiceMock
            .Setup(s => s.AddJobToQueueAsync(request, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(jobDto);

        ActionResult<JobQueuePrintJobDto> result = await _controller.QueueJobAsync(request);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Equal(jobDto, ok.Value);
    }

    [Fact]
    public async Task QueueJobAsync_WithIdempotencyConflict_ReturnsConflict()
    {
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            AssignedPrinterId = Guid.NewGuid(),
            Priority = PrintJobPriority.Normal,
        };

        _queueServiceMock
            .Setup(s => s.AddJobToQueueAsync(request, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new QueueJobIdempotencyConflictException("conflict"));

        ActionResult<JobQueuePrintJobDto> result = await _controller.QueueJobAsync(request);

        ConflictObjectResult conflict = Assert.IsType<ConflictObjectResult>(result.Result);
        Assert.Contains("idempotency_payload_mismatch", conflict.Value?.ToString());
    }

    [Fact]
    public async Task QueueJobAsync_WithNonExistentFile_ReturnsNotFound()
    {
        // Arrange
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            Priority = PrintJobPriority.Normal
        };

        _queueServiceMock
            .Setup(s => s.AddJobToQueueAsync(request, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobQueuePrintJobDto?)null);

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.QueueJobAsync(request);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        Assert.IsType<NotFoundObjectResult>(actionResult.Result);
    }

    [Fact]
    public async Task QueueJobAsync_WithPolicyValidationError_ReturnsBadRequest()
    {
        // Arrange
        var request = new QueuePrintJobDto
        {
            GcodeFileId = Guid.NewGuid(),
            Priority = PrintJobPriority.Normal
        };

        _queueServiceMock
            .Setup(s => s.AddJobToQueueAsync(request, It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ValidationException("Deadline is required by queue policy."));

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.QueueJobAsync(request);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        Assert.Contains("Deadline is required by queue policy.", badRequest.Value?.ToString());
    }

    [Fact]
    public async Task GetJobAsync_WithValidId_ReturnsOk()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var jobDto = new JobQueuePrintJobDto
        {
            Id = jobId,
            RowVersion = "job-row-version",
            Revision = 9,
            DispatchStateRowVersion = "dispatch-row-version",
            DispatchStateRevision = 14,
            GcodeFileId = Guid.NewGuid(),
            GcodeFileName = "test.gcode",
            Status = PrintJobStatus.Queued,
            Priority = PrintJobPriority.Low,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _queueServiceMock
            .Setup(s => s.GetJobAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(jobDto);

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.GetJobAsync(jobId);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        OkObjectResult okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        Assert.Equal(jobDto, okResult.Value);
        Assert.Equal("\"job-row-version\"", _controller.Response.Headers.ETag);
        Assert.Equal(
            "\"dispatch-row-version\"",
            _controller.Response.Headers["X-Dispatch-State-ETag"]);
    }

    [Fact]
    public async Task GetJobAsync_WithNonExistentId_ReturnsNotFound()
    {
        // Arrange
        var jobId = Guid.NewGuid();

        _queueServiceMock
            .Setup(s => s.GetJobAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobQueuePrintJobDto?)null);

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.GetJobAsync(jobId);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        Assert.IsType<NotFoundObjectResult>(actionResult.Result);
    }

    public static TheoryData<Exception> SanitizedReadFailures() => new()
    {
        new Microsoft.Data.Sqlite.SqliteException("disk I/O error: /var/lib/farm.db", 10),
        new Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException(
            "retries exhausted",
            new Microsoft.Data.Sqlite.SqliteException("disk I/O error: /var/lib/farm.db", 10)),
    };

    [Theory]
    [MemberData(nameof(SanitizedReadFailures))]
    public async Task GetJobAsync_StorageFailure_ReturnsSanitizedProblem(Exception failure)
    {
        Guid jobId = Guid.NewGuid();
        _queueServiceMock
            .Setup(s => s.GetJobAsync(jobId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        ActionResult<JobQueuePrintJobDto> result = await _controller.GetJobAsync(jobId);

        AssertSanitizedReadProblem(result);
    }

    [Theory]
    [MemberData(nameof(SanitizedReadFailures))]
    public async Task GetJobByRequestIdAsync_StorageFailure_ReturnsSanitizedProblem(Exception failure)
    {
        _queueServiceMock
            .Setup(s => s.GetJobByRequestIdAsync(It.IsAny<Guid>(), "request-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        ActionResult<JobQueuePrintJobDto> result = await _controller.GetJobByRequestIdAsync("request-1");

        AssertSanitizedReadProblem(result);
    }

    [Fact]
    public async Task GetJobAsync_UnexpectedDefect_IsLeftToTheGlobalHandler()
    {
        Guid jobId = Guid.NewGuid();
        _queueServiceMock
            .Setup(s => s.GetJobAsync(jobId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new NotSupportedException("defect"));

        await Assert.ThrowsAsync<NotSupportedException>(() => _controller.GetJobAsync(jobId));
    }

    [Fact]
    public async Task GetJobByRequestIdAsync_RetryExhaustedDefect_IsLeftToTheGlobalHandler()
    {
        _queueServiceMock
            .Setup(s => s.GetJobByRequestIdAsync(It.IsAny<Guid>(), "request-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException(
                "retries exhausted",
                new NotSupportedException("defect")));

        await Assert.ThrowsAsync<Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException>(
            () => _controller.GetJobByRequestIdAsync("request-1"));
    }

    private static void AssertSanitizedReadProblem(ActionResult<JobQueuePrintJobDto> result)
    {
        ObjectResult problem = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(500, problem.StatusCode);
        ProblemDetails details = Assert.IsType<ProblemDetails>(problem.Value);
        Assert.Equal("An error occurred while retrieving the job", details.Detail);
    }

    [Fact]
    public async Task GetJobAsync_InaccessibleResource_ReturnsHiddenNotFound()
    {
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options);
        Guid jobId = Guid.NewGuid();
        Mock<IQueueResourceAuthorizationService> authorization = new();
        authorization
            .Setup(service => service.CanAccessJobAsync(
                It.IsAny<ClaimsPrincipal>(),
                jobId,
                PrinterGroupAccessLevel.View,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        JobQueueController controller = CreateController(db, authorization.Object);

        ActionResult<JobQueuePrintJobDto> result = await controller.GetJobAsync(jobId);

        _ = Assert.IsType<NotFoundResult>(result.Result);
        _queueServiceMock.Verify(
            service => service.GetJobAsync(
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdateJobAsync_WithNullRequest_ReturnsBadRequest()
    {
        // Arrange
        var jobId = Guid.NewGuid();

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.UpdateJobAsync(jobId, null!);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        Assert.Equal("Request body is required", badRequest.Value);
    }

    [Fact]
    public async Task UpdateJobAsync_WithValidRequest_ReturnsOk()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var request = new UpdatePrintJobStatusDto
        {
            Status = PrintJobStatus.Printing,
            Priority = PrintJobPriority.High
        };

        var updatedDto = new JobQueuePrintJobDto
        {
            Id = jobId,
            GcodeFileId = Guid.NewGuid(),
            GcodeFileName = "test.gcode",
            Status = PrintJobStatus.Printing,
            Priority = PrintJobPriority.High,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _queueServiceMock
            .Setup(s => s.UpdateJobAsync(
                jobId,
                request,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(updatedDto);
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"dGVzdA==\"";

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.UpdateJobAsync(jobId, request);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        OkObjectResult okResult = Assert.IsType<OkObjectResult>(actionResult.Result);
        Assert.Equal(updatedDto, okResult.Value);
    }

    [Fact]
    public async Task UpdateJobAsync_WithNonExistentId_ReturnsNotFound()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var request = new UpdatePrintJobStatusDto
        {
            Status = PrintJobStatus.Printing
        };

        _queueServiceMock
            .Setup(s => s.UpdateJobAsync(
                jobId,
                request,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((JobQueuePrintJobDto?)null);
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"dGVzdA==\"";

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.UpdateJobAsync(jobId, request);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        Assert.IsType<NotFoundObjectResult>(actionResult.Result);
    }

    [Fact]
    public async Task UpdateJobAsync_WithPolicyValidationError_ReturnsBadRequest()
    {
        // Arrange
        var jobId = Guid.NewGuid();
        var request = new UpdatePrintJobStatusDto
        {
            DeadlineAtUtc = DateTime.UtcNow.AddMinutes(30)
        };

        _queueServiceMock
            .Setup(s => s.UpdateJobAsync(
                jobId,
                request,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ValidationException("Deadline must be at least 2 hour(s) in the future."));
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"dGVzdA==\"";

        // Act
        ActionResult<JobQueuePrintJobDto> result = await _controller.UpdateJobAsync(jobId, request);

        // Assert
        ActionResult<JobQueuePrintJobDto> actionResult = Assert.IsType<ActionResult<JobQueuePrintJobDto>>(result);
        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(actionResult.Result);
        Assert.Contains("Deadline must be at least 2 hour(s) in the future.", badRequest.Value?.ToString());
    }

    [Fact]
    public async Task DeleteJobAsync_WithValidId_ReturnsNoContent()
    {
        // Arrange
        var jobId = Guid.NewGuid();

        _queueServiceMock
            .Setup(s => s.RemoveJobAsync(
                jobId,
                It.IsAny<string?>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"dGVzdA==\"";

        // Act
        IActionResult result = await _controller.DeleteJobAsync(jobId);

        // Assert
        Assert.IsType<NoContentResult>(result);
    }

    [Fact]
    public async Task DeleteJobAsync_WithNonExistentOrActiveJob_ReturnsBadRequest()
    {
        // Arrange
        var jobId = Guid.NewGuid();

        _queueServiceMock
            .Setup(s => s.RemoveJobAsync(
                jobId,
                It.IsAny<string?>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"dGVzdA==\"";

        // Act
        IActionResult result = await _controller.DeleteJobAsync(jobId);

        // Assert
        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(result);
        Assert.Contains("Cannot delete the job", badRequest.Value?.ToString());
    }

    [Fact]
    public async Task DeleteJobAsync_WithException_ReturnsProblem()
    {
        // Arrange
        var jobId = Guid.NewGuid();

        _queueServiceMock
            .Setup(s => s.RemoveJobAsync(
                jobId,
                It.IsAny<string?>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Test exception"));
        _controller.ControllerContext.HttpContext.Request.Headers.IfMatch = "\"dGVzdA==\"";

        // Act
        IActionResult result = await _controller.DeleteJobAsync(jobId);

        // Assert
        ObjectResult problemResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(500, problemResult.StatusCode);
    }

    [Fact]
    public async Task HarvestJobAsync_MapsOkResultFromService()
    {
        var jobId = Guid.NewGuid();
        var expectedResponse = new Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse(
            jobId,
            DateTime.UtcNow,
            null,
            null,
            AlreadyHarvested: false,
            new List<Farm.Infrastructure.Dtos.PartsInventory.PartAdjustmentResponse>(),
            new List<Farm.Infrastructure.Dtos.PartsInventory.HarvestOutputResponse>());
        _partHarvestServiceMock
            .Setup(s => s.HarvestJobAsync(
                jobId,
                It.IsAny<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Services.PartsInventory.HarvestResult(
                Farm.Infrastructure.Services.PartsInventory.PartInventoryOutcome.Ok,
                expectedResponse,
                null));

        ActionResult<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse> result =
            await _controller.HarvestJobAsync(jobId, null, CancellationToken.None);

        OkObjectResult ok = Assert.IsType<OkObjectResult>(result.Result);
        Assert.Same(expectedResponse, ok.Value);
    }

    [Fact]
    public async Task HarvestJobAsync_JobNotCompleted_MapsToConflict()
    {
        var jobId = Guid.NewGuid();
        _partHarvestServiceMock
            .Setup(s => s.HarvestJobAsync(
                jobId,
                It.IsAny<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Services.PartsInventory.HarvestResult(
                Farm.Infrastructure.Services.PartsInventory.PartInventoryOutcome.JobNotCompleted,
                null,
                "not completed"));

        ActionResult<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse> result =
            await _controller.HarvestJobAsync(jobId, null, CancellationToken.None);

        ObjectResult conflict = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse problem =
            Assert.IsType<Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse>(conflict.Value);
        Assert.Equal("jobNotCompleted", problem.Code);
    }

    [Fact]
    public async Task HarvestJobAsync_GenericConflict_ReturnsTypedConflictResponse()
    {
        var jobId = Guid.NewGuid();
        _partHarvestServiceMock
            .Setup(s => s.HarvestJobAsync(
                jobId,
                It.IsAny<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Services.PartsInventory.HarvestResult(
                Farm.Infrastructure.Services.PartsInventory.PartInventoryOutcome.Conflict,
                null,
                "harvest conflict"));

        ActionResult<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse> result =
            await _controller.HarvestJobAsync(jobId, null, CancellationToken.None);

        ObjectResult conflict = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse problem =
            Assert.IsType<Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse>(conflict.Value);
        Assert.Equal("conflict", problem.Code);
    }

    [Fact]
    public async Task HarvestJobAsync_NoMappings_ReturnsCanonicalConflictProblemDetails()
    {
        var jobId = Guid.NewGuid();
        Guid projectFileId = Guid.NewGuid();
        Guid gcodeFileId = Guid.NewGuid();
        const string Guidance =
            "Configure a printed-part output mapping or resubmit with a complete explicit outputs[] list.";
        _partHarvestServiceMock
            .Setup(s => s.HarvestJobAsync(
                jobId,
                It.IsAny<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Services.PartsInventory.HarvestResult(
                Farm.Infrastructure.Services.PartsInventory.PartInventoryOutcome.NoMappings,
                null,
                "no mappings",
                MappingRequired: new Farm.Infrastructure.Dtos.PartsInventory.PartMappingRequiredResponse(
                    jobId,
                    projectFileId,
                    gcodeFileId,
                    Guidance)));

        ActionResult<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse> result =
            await _controller.HarvestJobAsync(jobId, null, CancellationToken.None);

        ObjectResult conflict = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("application/problem+json", conflict.ContentTypes);
        Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse problem =
            Assert.IsType<Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse>(conflict.Value);
        Assert.Equal("partMappingRequired", problem.Code);
        Assert.Equal(jobId, problem.JobId);
        Assert.Equal(projectFileId, problem.ProjectFileId);
        Assert.Equal(gcodeFileId, problem.GcodeFileId.Value);
        Assert.Equal(Guidance, problem.Guidance);
    }

    [Fact]
    public async Task HarvestJobAsync_WrongBin_ReturnsCanonicalConflictProblemDetails()
    {
        Guid jobId = Guid.NewGuid();
        var mismatches = new[]
        {
            new Farm.Infrastructure.Dtos.PartsInventory.WrongBinMismatchResponse(
                "SKU-A",
                "BIN-A",
                "BIN-B"),
        };
        _partHarvestServiceMock
            .Setup(service => service.HarvestJobAsync(
                jobId,
                It.IsAny<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobRequest>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Services.PartsInventory.HarvestResult(
                Farm.Infrastructure.Services.PartsInventory.PartInventoryOutcome.WrongBin,
                null,
                "wrong bin",
                new Farm.Infrastructure.Dtos.PartsInventory.WrongBinResponse(mismatches)));

        ActionResult<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse> result =
            await _controller.HarvestJobAsync(jobId, null, CancellationToken.None);

        ObjectResult conflict = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        Assert.Contains("application/problem+json", conflict.ContentTypes);
        Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse problem =
            Assert.IsType<Farm.Infrastructure.Dtos.PartsInventory.HarvestConflictResponse>(conflict.Value);
        Assert.Equal("wrongBin", problem.Code);
        IReadOnlyList<Farm.Infrastructure.Dtos.PartsInventory.WrongBinMismatchResponse> payload =
            Assert.IsAssignableFrom<IReadOnlyList<Farm.Infrastructure.Dtos.PartsInventory.WrongBinMismatchResponse>>(
                problem.Mismatches);
        Farm.Infrastructure.Dtos.PartsInventory.WrongBinMismatchResponse mismatch = Assert.Single(payload);
        Assert.Equal("SKU-A", mismatch.PartSku);
        Assert.Equal("BIN-A", mismatch.ExpectedBinCode);
        Assert.Equal("BIN-B", mismatch.ScannedBinCode);
    }

    [Fact]
    public async Task HarvestJobAsync_FeatureDisabled_Returns404WithoutCallingService()
    {
        _operatorFeatureGateMock
            .Setup(gate => gate.IsEnabled(OperatorFeature.PrintedPartsInventory))
            .Returns(false);
        _operatorFeatureGateMock
            .Setup(gate => gate.IsEnabledAsync(OperatorFeature.PrintedPartsInventory, It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(false));
        _operatorFeatureGateMock
            .Setup(gate => gate.GetFlagName(OperatorFeature.PrintedPartsInventory))
            .Returns("printedPartsInventoryEnabled");

        ActionResult<Farm.Infrastructure.Dtos.PartsInventory.HarvestJobResponse> result =
            await _controller.HarvestJobAsync(Guid.NewGuid(), null, CancellationToken.None);

        NotFoundObjectResult notFound = Assert.IsType<NotFoundObjectResult>(result.Result);
        ProblemDetails problem = Assert.IsType<ProblemDetails>(notFound.Value);
        Assert.Equal("featureDisabled", problem.Extensions["code"]);
        _partHarvestServiceMock.VerifyNoOtherCalls();
    }
}
