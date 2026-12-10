using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Security;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Services.Webhooks;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.AutoDispatch;

public sealed class AutoDispatchServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;

    public AutoDispatchServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        TestSqlitePragmaEnforcer.EnsureForeignKeysEnabled(_connection);

        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new AppDbContext(options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task MarkPreClearAsync_WhenQueuedJobsAlreadyExist_NotifiesDispatchTrigger()
    {
        Printer printer = await CreatePrinterAsync();
        LoadSpool(printer, 42);
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 1000, null, false));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: dispatchTrigger.Object);

        AutoDispatchStatusDto status = await service.MarkPreClearAsync(printer.Id);

        status.BedPreConfirmed.Should().BeTrue();
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(printer.Id), Times.Once);
    }

    [Fact]
    public async Task MarkPreClearAsync_WhenQueuedJobFilamentIsUnknown_PreConfirmsBedAndNotifiesDispatch()
    {
        // Issue #3947: no spool assigned means filament tracking is off, not that the
        // automatic dispatch path must wait for an operator confirmation.
        Printer printer = await CreatePrinterAsync();
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchTrigger: dispatchTrigger.Object);

        AutoDispatchStatusDto status = await service.MarkPreClearAsync(printer.Id);

        status.BedPreConfirmed.Should().BeTrue();
        dispatchTrigger.Verify(
            trigger => trigger.NotifyJobQueued(printer.Id),
            Times.Once);
    }

    [Fact]
    public async Task MarkPreClearAsync_WhenQueuedJobMaterialMismatches_PreConfirmsBedAndNotifiesDispatch()
    {
        // Issue #3947: a known material mismatch is advisory and never withholds pre-clear.
        Printer printer = await CreatePrinterAsync();
        LoadSpool(printer, 42);
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PETG";
        queuedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 1000, null, false));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: dispatchTrigger.Object);

        AutoDispatchStatusDto status = await service.MarkPreClearAsync(printer.Id);

        status.BedPreConfirmed.Should().BeTrue();
        dispatchTrigger.Verify(
            trigger => trigger.NotifyJobQueued(printer.Id),
            Times.Once);
    }

    [Fact]
    public async Task MarkPreClearAsync_WhenPrinterHasPausedJob_RejectsBedPreClear()
    {
        Printer printer = await CreatePrinterAsync();
        await CreateJobAsync(printer, "paused-job", PrintJobStatus.Paused);
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);
        long dispatchRevision = await _db.PrinterDispatchStates
            .Where(state => state.PrinterId == printer.Id)
            .Select(state => state.Revision)
            .SingleAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchTrigger: dispatchTrigger.Object);

        Func<Task> act = async () => _ = await service.MarkPreClearAsync(printer.Id);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*occupies printer*");
        PrinterDispatchState persistedState = await _db.PrinterDispatchStates
            .AsNoTracking().SingleAsync(state => state.PrinterId == printer.Id);
        persistedState.AutoDispatchState.Should().Be(AutoDispatchState.None);
        persistedState.BedPreConfirmed.Should().BeFalse();
        persistedState.Revision.Should().Be(dispatchRevision);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task TransitionToPendingReadyAsync_WhenQueuedJobsExistAndBedIsNotPreCleared_SetsPendingReadyAndBroadcastsStatus()
    {
        Printer printer = await CreatePrinterAsync();
        await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);

        var (hubContext, clientProxy) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<IWebhookService> webhookService = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            webhookService: webhookService.Object,
            dispatchTrigger: dispatchTrigger.Object);

        await service.TransitionToPendingReadyAsync(printer.Id);

        Printer persistedPrinter = await _db.Printers.Include(p => p.DispatchState).SingleAsync(p => p.Id == printer.Id);
        persistedPrinter.DispatchState!.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        persistedPrinter.DispatchState!.BedPreConfirmed.Should().BeFalse();

        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                "autodispatchstatechanged",
                It.Is<object?[]>(args => MatchesStatusEvent(
                    args,
                    printer.Id,
                    nameof(AutoDispatchState.PendingReady),
                    1,
                    "Bed Clear Confirmed",
                    false,
                    "Waiting for operator")),
                It.IsAny<CancellationToken>()),
            Times.Once);
        webhookService.Verify(service => service.Enqueue("printer.autodispatch_pending", It.IsAny<object>()), Times.Once);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task TransitionToPendingReadyAsync_WhenPrinterHasPausedJob_RemainsNotReady()
    {
        Printer printer = await CreatePrinterAsync();
        await CreateJobAsync(printer, "paused-job", PrintJobStatus.Paused);
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);
        long dispatchRevision = await _db.PrinterDispatchStates
            .Where(state => state.PrinterId == printer.Id)
            .Select(state => state.Revision)
            .SingleAsync();

        var (hubContext, clientProxy) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<IWebhookService> webhookService = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            webhookService: webhookService.Object,
            dispatchTrigger: dispatchTrigger.Object);

        await service.TransitionToPendingReadyAsync(printer.Id);

        PrinterDispatchState persistedState = await _db.PrinterDispatchStates
            .AsNoTracking().SingleAsync(state => state.PrinterId == printer.Id);
        persistedState.AutoDispatchState.Should().Be(AutoDispatchState.None);
        persistedState.BedPreConfirmed.Should().BeFalse();
        persistedState.Revision.Should().Be(dispatchRevision);
        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        webhookService.Verify(service => service.Enqueue(It.IsAny<string>(), It.IsAny<object>()), Times.Never);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenPrinterIsPendingReadyWithQueuedJob_TransitionsToReadyAndNotifiesDispatchTrigger()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState { PrinterId = printer.Id, AutoDispatchState = AutoDispatchState.PendingReady };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();

        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();

        var (hubContext, clientProxy) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 1000, null, false));
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: dispatchTrigger.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.NextJob.Should().NotBeNull();
        result.NextJob!.Id.Should().Be(queuedJob.Id);
        result.FilamentCheck.Should().NotBeNull();
        result.FilamentCheck!.Sufficient.Should().BeTrue();
        result.FilamentCheck.Outcome.Should().Be(FilamentCheckOutcome.Compatible);
        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();

        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                "autodispatchstatechanged",
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenDispatchOutcomeIsUnknown_ReturnsReconciliationPending()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(
            printer,
            "unknown-outcome-job",
            queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(
                42,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new SpoolmanSpoolDto(
                    42,
                    "PLA spool",
                    "PLA",
                    1000,
                    null,
                    false));
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueuedPrintJobDto
            {
                Id = queuedJob.Id.ToString(),
                AssignedPrinterId = printer.Id.ToString(),
                Status = nameof(PrintJobStatus.Starting),
                DispatchResult = new DispatchAttemptResultDto
                {
                    Outcome = DispatchAttemptOutcome.Unknown,
                },
            });
        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result =
            await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        result.DispatchOutcome.Should().Be(
            nameof(DispatchAttemptOutcome.Unknown));
        result.DispatchReconciliationPending.Should().BeTrue();
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task TransitionToPendingReadyAsync_WhenBedWasPreCleared_DispatchesExactReviewedJob()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.None,
            BedPreConfirmed = true,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob reviewedJob = await CreateQueuedJobAsync(
            printer,
            "reviewed-pre-clear-job",
            queuePosition: 1);
        reviewedJob.RequiredMaterialType = "PLA";
        reviewedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(
                42,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new SpoolmanSpoolDto(
                    42,
                    "PLA spool",
                    "PLA",
                    1000,
                    null,
                    false));
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                reviewedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                Convert.ToBase64String(reviewedJob.RowVersion!),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(reviewedJob.Id, printer.Id));
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: dispatchTrigger.Object,
            jobDispatchService: jobDispatchService.Object);

        await service.TransitionToPendingReadyAsync(printer.Id);

        jobDispatchService.VerifyAll();
        dispatchTrigger.Verify(
            trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()),
            Times.Never);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenKnownMaterialMismatches_DispatchesWithAdvisoryWarning()
    {
        // Issue #3947: a known material mismatch is advisory and never holds a standard job.
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "mismatch-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PETG";
        queuedJob.EstimatedFilamentUsage = 100;
        await _db.SaveChangesAsync();

        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 500, null, false));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Incompatible);
        result.FilamentCheck.MaterialMismatch.Should().BeTrue();
        result.FilamentCheck.Message.Should().Be("Material mismatch: loaded PLA, job requires PETG");
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenFilamentWeightIsInsufficient_Dispatches()
    {
        // Issue #3947: insufficient remaining weight is advisory and never holds a standard job.
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "low-weight-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.EstimatedFilamentUsage = 500;
        await _db.SaveChangesAsync();

        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 10, null, false));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Incompatible);
        result.FilamentCheck.Sufficient.Should().BeFalse();
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenLegacyMaterialOverrideIsSent_DispatchesAndLogsMismatch()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "mismatch-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PETG";
        queuedJob.EstimatedFilamentUsage = 100;
        await _db.SaveChangesAsync();

        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 500, null, false));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        const string actorSubject = "8a196a30-022e-4c5f-92e6-dc13677b5bf6";
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                actorSubject,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    authorization.Outcome == nameof(FilamentCheckOutcome.Incompatible) &&
                    authorization.Reason == "Material mismatch: loaded PLA, job requires PETG"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Farm.Infrastructure.Dtos.PrintQueue.QueuedPrintJobDto
            {
                Id = queuedJob.Id.ToString(),
                AssignedPrinterId = printer.Id.ToString(),
                Status = nameof(PrintJobStatus.Printing),
                DispatchResult = new Farm.Infrastructure.Dtos.PrintQueue.DispatchAttemptResultDto
                {
                    Outcome = DispatchAttemptOutcome.Accepted,
                },
            });
        Mock<ILogger<AutoDispatchService>> logger = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            logger.Object,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: dispatchTrigger.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(
            printer.Id,
            printer.DispatchState.RowVersion ?? [],
            confirmFilamentOverride: true,
            actorSubject: actorSubject,
            expectedOverrideJobVersion: queuedJob.RowVersion,
            expectedFilamentCheckVersion: null);

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        result.FilamentCheck!.Message.Should().Be("Material mismatch: loaded PLA, job requires PETG");
        dispatchTrigger.Verify(
            trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()),
            Times.Never);
        jobDispatchService.VerifyAll();
        logger.Verify(
            candidate => candidate.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((value, _) =>
                    value.ToString()!.Contains("Material mismatch: loaded PLA, job requires PETG", StringComparison.Ordinal)),
                It.IsAny<Exception>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenNoSpoolIsAssigned_DispatchesWithoutFilamentOverride()
    {
        // Issue #3947: an unknown spool never blocks a print; it proceeds untracked.
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "unknown-filament-job", queuePosition: 1);
        Mock<IJobDispatchService> jobDispatchService = new(MockBehavior.Strict);
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved &&
                    authorization.Outcome == nameof(FilamentCheckOutcome.Unknown)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchTrigger: new Mock<IAutoDispatchTrigger>().Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Unknown);
        result.FilamentCheck.Message.Should().Be("No spool is assigned to the printer.");
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenSpoolIsBoundToPrimaryToolhead_ChecksThatSpool()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        _db.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Primary",
            Index = 0,
            IsPrimary = true,
            ToolheadType = ToolheadType.Physical,
            CurrentSpoolId = 110,
            CurrentMaterial = "ASA",
        });
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "toolhead-spool-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "ASA";
        queuedJob.EstimatedFilamentUsage = 50;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(110, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(110, "ASA spool", "ASA", 800, null, false));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved &&
                    authorization.LoadedMaterial == "ASA"),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: new Mock<IAutoDispatchTrigger>().Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        jobDispatchService.VerifyAll();
        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Compatible);
        result.FilamentCheck.LoadedMaterial.Should().Be("ASA");
        result.FilamentCheck.RemainingWeightG.Should().Be(800);
        result.RequiresFilamentOverride.Should().BeFalse();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenToolheadSpoolMaterialMismatches_ReportsIncompatible()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        _db.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Primary",
            Index = 0,
            IsPrimary = true,
            ToolheadType = ToolheadType.Physical,
            CurrentSpoolId = 110,
        });
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "toolhead-mismatch-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PETG";
        queuedJob.EstimatedFilamentUsage = 50;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(110, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(110, "ASA spool", "ASA", 800, null, false));
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PETG spool", "PETG", 800, null, false));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(dispatch => dispatch.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: new Mock<IAutoDispatchTrigger>().Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Incompatible);
        result.FilamentCheck.MaterialMismatch.Should().BeTrue();
        result.FilamentCheck.LoadedMaterial.Should().Be("ASA");
        result.RequiresFilamentOverride.Should().BeFalse();
        result.DispatchInitiated.Should().BeTrue();
    }

    [Theory]
    [InlineData("PETG", FilamentCheckOutcome.Compatible, false)]
    [InlineData("PLA", FilamentCheckOutcome.Incompatible, true)]
    public async Task MarkReadyAsync_WhenJobUsesOnlySecondTool_ComparesThatToolsRequiredMaterial(
        string t1SpoolMaterial,
        FilamentCheckOutcome expectedOutcome,
        bool expectedMismatch)
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        for (int index = 0; index < 2; index++)
        {
            _db.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = $"T{index}",
                Index = index,
                IsPrimary = index == 0,
                ToolheadType = ToolheadType.Physical,
                CurrentSpoolId = 110 + index,
            });
        }

        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "second-tool-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.RequiredMaterialsPerTool =
        [
            new PrintJobToolMaterialRequirement(1, "PETG", null, 50),
        ];
        queuedJob.EstimatedFilamentUsage = 50;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new(MockBehavior.Strict);
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(111, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(111, "T1 spool", t1SpoolMaterial, 800, null, false));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(dispatch => dispatch.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: new Mock<IAutoDispatchTrigger>().Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.FilamentCheck!.Outcome.Should().Be(expectedOutcome);
        result.FilamentCheck.MaterialMismatch.Should().Be(expectedMismatch);
        result.FilamentCheck.RequiredMaterial.Should().Be("PETG");
        result.FilamentCheck.LoadedMaterial.Should().Be(t1SpoolMaterial);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenMultiToolJobCannotIdentifyToolhead_ReturnsUnknown()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        for (int index = 0; index < 2; index++)
        {
            _db.Toolheads.Add(new Toolhead
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                Name = $"T{index}",
                Index = index,
                IsPrimary = index == 0,
                ToolheadType = ToolheadType.Physical,
                CurrentSpoolId = 110 + index,
            });
        }

        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "multi-tool-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "ASA";
        queuedJob.EstimatedFilamentUsage = 50;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new(MockBehavior.Strict);
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(dispatch => dispatch.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: new Mock<IAutoDispatchTrigger>().Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Unknown);
        result.FilamentCheck.Message.Should().Be(
            "The toolhead this job will use could not be determined, so its spool could not be verified.");
        result.RequiresFilamentOverride.Should().BeFalse();
        result.DispatchInitiated.Should().BeTrue();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenClaimFilamentChanges_ReturnsCurrentJobRevision()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(
            printer,
            "claim-changed-filament-job",
            queuePosition: 1);
        queuedJob.RequiredMaterialType = "PETG";
        queuedJob.EstimatedFilamentUsage = 100;
        await _db.SaveChangesAsync();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(
                42,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(
                42,
                "PLA spool",
                "PLA",
                500,
                null,
                false));
        FilamentCheckResult changedCheck = new()
        {
            Outcome = FilamentCheckOutcome.Incompatible,
            Sufficient = false,
            RemainingWeightG = 20,
            RequiredWeightG = 100,
            LoadedMaterial = "PLA",
            RequiredMaterial = "PETG",
            MaterialMismatch = true,
            Message = "Only 20g remaining, job requires 100g",
        };
        byte[] changedCheckVersion =
            FilamentPreflightEvaluator.ComputeVersion(changedCheck);
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                "operator-claim-change",
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization>(),
                It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                queuedJob.Priority++;
                _db.SaveChanges();
            })
            .ThrowsAsync(new FilamentCheckChangedException(
                changedCheck,
                changedCheckVersion));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            jobDispatchService: jobDispatchService.Object);

        string reviewedJobETag = Convert.ToBase64String(queuedJob.RowVersion!);
        AutoDispatchReadyResult changedChallenge = await service.MarkReadyAsync(
            printer.Id,
            printer.DispatchState.RowVersion ?? [],
            confirmFilamentOverride: true,
            actorSubject: "operator-claim-change",
            expectedOverrideJobVersion: Convert.FromBase64String(reviewedJobETag),
            expectedFilamentCheckVersion: null);

        changedChallenge.FilamentCheckChanged.Should().BeTrue();
        changedChallenge.DispatchInitiated.Should().BeFalse();
        changedChallenge.RequiresFilamentOverride.Should().BeFalse();
        changedChallenge.NextJob!.JobETag.Should().Be(
            changedChallenge.Status.NextJobETag);
        changedChallenge.NextJob.JobETag.Should().NotBe(reviewedJobETag);
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenSpoolmanThrows_ReturnsUnknownAndStillDispatches()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "spoolman-error-job", queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.EstimatedFilamentUsage = 100;
        await _db.SaveChangesAsync();

        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Spoolman unavailable"));
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IJobDispatchService> jobDispatchService = new(MockBehavior.Strict);
        jobDispatchService
            .Setup(dispatch => dispatch.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: new Mock<IAutoDispatchTrigger>().Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentCheck!.Outcome.Should().Be(FilamentCheckOutcome.Unknown);
        result.FilamentCheck.Sufficient.Should().BeFalse();
        result.FilamentCheck.Message.Should().Be(
            "Filament verification failed because Spoolman could not be reached.");
        jobDispatchService.VerifyAll();
    }

    private static Farm.Infrastructure.Dtos.PrintQueue.QueuedPrintJobDto AcceptedDispatch(
        Guid jobId,
        Guid printerId) =>
        new()
        {
            Id = jobId.ToString(),
            AssignedPrinterId = printerId.ToString(),
            Status = nameof(PrintJobStatus.Printing),
            DispatchResult = new Farm.Infrastructure.Dtos.PrintQueue.DispatchAttemptResultDto
            {
                Outcome = DispatchAttemptOutcome.Accepted,
            },
        };

    [Fact]
    public async Task MarkReadyAsync_WhenPrinterHasPausedJob_RejectsStaleReadyConfirmation()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
            BedPreConfirmed = true,
        };
        await _db.SaveChangesAsync();
        await CreateJobAsync(printer, "paused-job", PrintJobStatus.Paused);
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);

        var (hubContext, clientProxy) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchTrigger: dispatchTrigger.Object);

        Func<Task> act = async () => _ = await service.MarkReadyAsync(printer.Id);

        await act.Should().ThrowAsync<InvalidOperationException>();
        Printer persistedPrinter = await _db.Printers
            .Include(p => p.DispatchState)
            .SingleAsync(p => p.Id == printer.Id);
        persistedPrinter.DispatchState!.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        persistedPrinter.DispatchState.BedPreConfirmed.Should().BeTrue();
        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenAutoDispatchIsOff_ThrowsTypedErrorNamingPrinter()
    {
        Printer printer = await CreatePrinterAsync();
        printer.AutoDispatchEnabled = false;
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        await _db.SaveChangesAsync();
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchTrigger: dispatchTrigger.Object);

        Func<Task> act = async () => _ = await service.MarkReadyAsync(printer.Id);

        (await act.Should().ThrowAsync<AutoDispatchDisabledException>())
            .Which.Message.Should().Be(
                "Auto-dispatch is off for AutoDispatch Service Test Printer, so no job was started. " +
                "Start the next job manually, or turn auto-dispatch on for this printer.");
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task SkipNextJobAsync_WhenQueuedJobsRemain_StaysPendingReadyAndCancelsOnlyNextJob()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState { PrinterId = printer.Id, AutoDispatchState = AutoDispatchState.PendingReady };
        await _db.SaveChangesAsync();

        PrintJob firstJob = await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);
        PrintJob secondJob = await CreateQueuedJobAsync(printer, "queued-job-2", queuePosition: 2);

        var (hubContext, clientProxy) = CreateHubContextMockWithProxy();
        Mock<IFilamentCoverageBroadcaster> coverageBroadcaster = new(MockBehavior.Strict);
        coverageBroadcaster.Setup(b => b.BroadcastPrinterChangedAsync(
                printer.Id,
                FilamentCoverageChangeReasons.QueueChanged,
                It.IsAny<CancellationToken>()))
            .Callback(() => _db.PrintJobs.Single(job => job.Id == firstJob.Id).Status
                .Should().Be(PrintJobStatus.Cancelled))
            .Returns(Task.CompletedTask);
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            coverageBroadcaster: coverageBroadcaster.Object);

        AutoDispatchStatusDto status = await service.SkipNextJobAsync(printer.Id);

        status.State.Should().Be(nameof(AutoDispatchState.PendingReady));
        status.QueueDepth.Should().Be(1);
        status.ReadyGateChecks.Should().Contain(check =>
            check.Name == "Jobs in Queue"
            && check.Passed
            && check.Message.Contains("1 job queued"));

        PrintJob persistedFirstJob = await _db.PrintJobs.SingleAsync(job => job.Id == firstJob.Id);
        PrintJob persistedSecondJob = await _db.PrintJobs.SingleAsync(job => job.Id == secondJob.Id);
        persistedFirstJob.Status.Should().Be(PrintJobStatus.Cancelled);
        persistedSecondJob.Status.Should().Be(PrintJobStatus.Queued);

        Printer persistedPrinter = await _db.Printers.Include(p => p.DispatchState).SingleAsync(p => p.Id == printer.Id);
        persistedPrinter.DispatchState!.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);

        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                "autodispatchstatechanged",
                It.Is<object?[]>(args => MatchesStatusEvent(
                    args,
                    printer.Id,
                    nameof(AutoDispatchState.PendingReady),
                    1)),
                It.IsAny<CancellationToken>()),
            Times.Once);
        coverageBroadcaster.VerifyAll();
    }

    [Fact]
    public async Task SkipNextJobAsync_WhenNoQueuedJob_DoesNotBroadcastCoverage()
    {
        Printer printer = await CreatePrinterAsync();
        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IFilamentCoverageBroadcaster> coverageBroadcaster = new(MockBehavior.Strict);
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            coverageBroadcaster: coverageBroadcaster.Object);

        _ = await service.SkipNextJobAsync(printer.Id);

        coverageBroadcaster.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetStatusAsync_WhenPrinterIsPendingReady_PopulatesAttentionDetails()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState { PrinterId = printer.Id, AutoDispatchState = AutoDispatchState.PendingReady };
        await _db.SaveChangesAsync();
        await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.AttentionMessage.Should().Be("Print completed. 1 queued job is blocked until you clear the bed and confirm ready. Once confirmed, the next queued job will start automatically.");
    }

    [Fact]
    public async Task GetStatusAsync_WhenPrinterHasPausedJob_ReportsPausedWithoutClearBedPrompt()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
            BedPreConfirmed = true,
        };
        await _db.SaveChangesAsync();
        await CreateJobAsync(printer, "paused-job", PrintJobStatus.Paused);
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.State.Should().Be(nameof(PrintJobStatus.Paused));
        status.IsReady.Should().BeFalse();
        status.CurrentJobName.Should().Be("paused-job");
        status.AttentionMessage.Should().BeNull();
        status.ReadyGateChecks.Should().Contain(check =>
            check.Name == "Bed Clear Confirmed"
            && !check.Passed
            && check.Message == "Paused job still occupies the printer");
    }

    [Fact]
    public async Task GetAllStatusAsync_WhenPrinterHasPausedJob_ReportsPrinterBusy()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.Ready,
        };
        await _db.SaveChangesAsync();
        await CreateJobAsync(printer, "paused-job", PrintJobStatus.Paused);
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchGlobalStatusDto result = await service.GetAllStatusAsync();

        AutoDispatchStatusDto status = result.Printers.Should().ContainSingle().Subject;
        status.State.Should().Be(nameof(PrintJobStatus.Paused));
        status.IsReady.Should().BeFalse();
        status.CurrentJobName.Should().Be("paused-job");
        status.AttentionMessage.Should().BeNull();
    }

    [Theory]
    [InlineData(PrintJobStatus.Starting)]
    [InlineData(PrintJobStatus.Printing)]
    public async Task GetStatusAsync_WhenPrinterHasActiveJob_ReportsOccupyingState(
        PrintJobStatus jobStatus)
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        await _db.SaveChangesAsync();
        await CreateJobAsync(printer, "active-job", jobStatus);
        await CreateQueuedJobAsync(printer, "queued-job", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.State.Should().Be(jobStatus.ToString());
        status.IsReady.Should().BeFalse();
        status.CurrentJobName.Should().Be("active-job");
        status.AttentionMessage.Should().BeNull();
        status.ReadyGateChecks.Should().Contain(check =>
            check.Name == "Bed Clear Confirmed"
            && !check.Passed
            && check.Message == "Active job still occupies the printer");
    }

    [Fact]
    public async Task MarkPreClearAsync_WhenQueuedJobExists_PopulatesReadyAttentionMessage()
    {
        Printer printer = await CreatePrinterAsync();
        LoadSpool(printer, 42);
        PrintJob queuedJob = await CreateQueuedJobAsync(
            printer,
            "queued-job-1",
            queuePosition: 1);
        queuedJob.RequiredMaterialType = "PLA";
        queuedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 1000, null, false));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchTrigger: dispatchTrigger.Object);

        AutoDispatchStatusDto status = await service.MarkPreClearAsync(printer.Id);

        status.BedPreConfirmed.Should().BeTrue();
        status.AttentionMessage.Should().Be("Bed is clear. The next queued job will start automatically.");
    }

    [Fact]
    public async Task GetStatusAsync_WhenPrinterIsInMaintenanceWithQueuedJob_PopulatesAttentionMessage()
    {
        Printer printer = await CreatePrinterAsync();
        printer.InMaintenance = true;
        await _db.SaveChangesAsync();
        await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.AttentionMessage.Should().Be("Printer is in maintenance mode. 1 queued job will not start until maintenance is complete and the printer is available.");
    }

    [Fact]
    public async Task GetStatusAsync_WhenNextJobIsUnassignedCandidate_RedactsNameKindAndRevision()
    {
        // Regression test for #1324: a job that has merely scored as dispatch-eligible for
        // this printer — but is not actually assigned to it — must not leak its name, kind,
        // or pinned config revision to viewers authorized only for this printer's group.
        Printer printer = await CreatePrinterAsync();
        PrintJob unassignedJob = await CreateUnassignedQueuedJobAsync(
            "another-tenants-secret-job-name",
            queuePosition: 1);
        unassignedJob.PinnedPrinterConfigRevision = 7;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IDispatchScorer> dispatchScorer = CreateScorerReturningEligible(unassignedJob.Id, printer.Id);
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchScorer: dispatchScorer.Object);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.NextJobId.Should().Be(unassignedJob.Id);
        status.NextJobName.Should().BeNull();
        status.NextJobKind.Should().BeNull();
        status.NextJobPrinterConfigRevision.Should().BeNull();
    }

    [Fact]
    public async Task GetStatusAsync_MixedScopes_UsesEligibleScopeHeadsAndIgnoresOtherScopePositions()
    {
        Printer printer = await CreatePrinterAsync();
        DateTime queuedAt = DateTime.UtcNow;
        PrintJob assignedJob = await CreateQueuedJobAsync(printer, "assigned-head", queuePosition: 10);
        PrintJob ineligibleUnassignedHead = await CreateUnassignedQueuedJobAsync("ineligible-unassigned-head", queuePosition: 1);
        PrintJob eligibleUnassignedJob = await CreateUnassignedQueuedJobAsync("eligible-unassigned-job", queuePosition: 2);
        assignedJob.QueuedAt = queuedAt;
        ineligibleUnassignedHead.QueuedAt = queuedAt.AddMinutes(1);
        eligibleUnassignedJob.QueuedAt = queuedAt.AddMinutes(2);
        await _db.SaveChangesAsync();

        DispatchScore eliminated = new(
            printer.Id,
            printer.Name,
            TotalScore: 0,
            ScoreBreakdown: new Dictionary<string, FactorScore>(),
            Eliminated: true,
            EliminationReasons: ["Not compatible"]);
        DispatchScore eligible = new(
            printer.Id,
            printer.Name,
            TotalScore: 100,
            ScoreBreakdown: new Dictionary<string, FactorScore>(),
            Eliminated: false,
            EliminationReasons: []);
        Mock<IDispatchScorer> dispatchScorer = new();
        dispatchScorer
            .Setup(scorer => scorer.ScorePrintersForJobAsync(ineligibleUnassignedHead.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([eliminated]);
        dispatchScorer
            .Setup(scorer => scorer.ScorePrintersForJobAsync(eligibleUnassignedJob.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync([eligible]);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchScorer: dispatchScorer.Object);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.NextJobId.Should().Be(assignedJob.Id);
    }

    [Fact]
    public async Task GetAllStatusAsync_WhenNextJobIsUnassignedCandidate_RedactsNameKindAndRevision()
    {
        Printer printer = await CreatePrinterAsync();
        PrintJob unassignedJob = await CreateUnassignedQueuedJobAsync(
            "another-tenants-secret-job-name",
            queuePosition: 1);
        unassignedJob.PinnedPrinterConfigRevision = 7;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IDispatchScorer> dispatchScorer = CreateScorerReturningEligible(unassignedJob.Id, printer.Id);
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchScorer: dispatchScorer.Object);

        AutoDispatchGlobalStatusDto result = await service.GetAllStatusAsync();

        AutoDispatchStatusDto status = result.Printers.Should().ContainSingle().Subject;
        status.NextJobId.Should().Be(unassignedJob.Id);
        status.NextJobName.Should().BeNull();
        status.NextJobKind.Should().BeNull();
        status.NextJobPrinterConfigRevision.Should().BeNull();
    }

    [Fact]
    public async Task GetStatusAsync_WhenNextJobIsAssignedToPrinter_ReturnsFullNameKindAndRevision()
    {
        // Regression guard: once a job IS assigned to the printer, the full fields must
        // still be delivered — the redaction must not over-apply to the legitimate case.
        Printer printer = await CreatePrinterAsync();
        PrintJob assignedJob = await CreateQueuedJobAsync(printer, "assigned-job-name", queuePosition: 1);
        assignedJob.JobKind = JobKind.Standard;
        assignedJob.PinnedPrinterConfigRevision = 9;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.NextJobId.Should().Be(assignedJob.Id);
        status.NextJobName.Should().Be("assigned-job-name");
        status.NextJobKind.Should().Be(nameof(JobKind.Standard));
        status.NextJobPrinterConfigRevision.Should().Be(9);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenNextJobIsUnassignedCandidate_RedactsNameKindAndRevisionInBlockedResponse()
    {
        // Regression test for #1324: a job that merely scored as dispatch-eligible for this
        // printer — but was never assigned to it — must not leak its name, kind, or pinned
        // config revision through the ready-dispatch RPC response either, mirroring the
        // redaction applied to the SignalR status broadcast.
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();
        PrintJob unassignedJob = await CreateUnassignedQueuedJobAsync(
            "another-tenants-secret-job-name",
            queuePosition: 1);
        unassignedJob.PinnedPrinterConfigRevision = 7;
        unassignedJob.RequiredMaterialType = "PETG";
        unassignedJob.EstimatedFilamentUsage = 10;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IDispatchScorer> dispatchScorer = CreateScorerReturningEligible(unassignedJob.Id, printer.Id);
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 1000, null, false));
        FilamentCheckResult changedCheck = new()
        {
            Outcome = FilamentCheckOutcome.Incompatible,
            Sufficient = true,
            LoadedMaterial = "PLA",
            RequiredMaterial = "PETG",
            MaterialMismatch = true,
            Message = "Material mismatch: loaded PLA, job requires PETG",
        };
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(dispatch => dispatch.DispatchBedClearConfirmedJobAsync(
                unassignedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new FilamentCheckChangedException(
                changedCheck,
                FilamentPreflightEvaluator.ComputeVersion(changedCheck)));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchScorer: dispatchScorer.Object,
            jobDispatchService: jobDispatchService.Object);

        // The claim reports a filament race, so dispatch is not initiated and nextJob has
        // not been assigned to this printer.
        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeFalse();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.NextJob.Should().NotBeNull();
        result.NextJob!.Id.Should().Be(unassignedJob.Id);
        result.NextJob.Name.Should().BeEmpty();
        result.NextJob.JobKind.Should().BeEmpty();
        result.NextJob.ExpectedPrinterConfigRevision.Should().BeNull();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenUnassignedCandidateJobIsDispatched_ReturnsFullNameKindAndRevision()
    {
        // Regression guard: once the previously-unassigned candidate job IS actually
        // dispatched to this printer, the RPC response must still deliver full details —
        // the redaction must not over-apply once assignment genuinely occurs.
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        LoadSpool(printer, 42);
        await _db.SaveChangesAsync();

        PrintJob unassignedJob = await CreateUnassignedQueuedJobAsync("now-dispatched-job", queuePosition: 1);
        unassignedJob.RequiredMaterialType = "PLA";
        unassignedJob.EstimatedFilamentUsage = 10;
        unassignedJob.PinnedPrinterConfigRevision = 3;
        await _db.SaveChangesAsync();

        var (hubContext, _) = CreateHubContextMockWithProxy();
        Mock<IDispatchScorer> dispatchScorer = CreateScorerReturningEligible(unassignedJob.Id, printer.Id);
        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(42, "PLA spool", "PLA", 1000, null, false));
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                unassignedJob.Id,
                printer.Id,
                QueueActorIdentity.AutoDispatch,
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization =>
                    !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(unassignedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolmanService.Object,
            dispatchScorer: dispatchScorer.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(printer.Id);

        result.DispatchInitiated.Should().BeTrue();
        result.NextJob.Should().NotBeNull();
        result.NextJob!.Id.Should().Be(unassignedJob.Id);
        result.NextJob.Name.Should().Be("now-dispatched-job");
        result.NextJob.JobKind.Should().Be(nameof(JobKind.Standard));
        result.NextJob.ExpectedPrinterConfigRevision.Should().Be(3);
    }

    private static Mock<IDispatchScorer> CreateScorerReturningEligible(Guid jobId, Guid printerId)
    {
        Mock<IDispatchScorer> dispatchScorer = new();
        dispatchScorer
            .Setup(scorer => scorer.ScorePrintersForJobAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new DispatchScore(
                    printerId,
                    "Test Printer",
                    TotalScore: 100,
                    ScoreBreakdown: new Dictionary<string, FactorScore>(),
                    Eliminated: false,
                    EliminationReasons: []),
            ]);
        return dispatchScorer;
    }

    private async Task<PrintJob> CreateUnassignedQueuedJobAsync(string name, int queuePosition)
    {
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            AssignedPrinterId = null,
            Status = PrintJobStatus.Queued,
            Priority = 0,
            QueuePosition = queuePosition,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };

        _db.PrintJobs.Add(job);
        await _db.SaveChangesAsync();
        return job;
    }

    private void LoadSpool(Printer printer, int spoolId) =>
        _db.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder 1",
            Index = 0,
            IsPrimary = true,
            ToolheadType = ToolheadType.Physical,
            CurrentSpoolId = spoolId,
        });

    private async Task<Printer> CreatePrinterAsync()
    {
        Manufacturer manufacturer = new()
        {
            Id = Guid.NewGuid(),
            Name = "Test Manufacturer",
        };
        PrinterModel model = new()
        {
            Id = Guid.NewGuid(),
            Name = "Test Model",
            ManufacturerId = manufacturer.Id,
        };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "AutoDispatch Service Test Printer",
            ServerUrl = $"http://autodispatch-service-test-{Guid.NewGuid():N}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            AutoDispatchEnabled = true,
            IsEnabled = true,
            IsAvailable = true,
        };

        _db.Manufacturers.Add(manufacturer);
        _db.PrinterModels.Add(model);
        _db.Printers.Add(printer);
        await _db.SaveChangesAsync();

        return printer;
    }

    private Task<PrintJob> CreateQueuedJobAsync(Printer printer, string name, int queuePosition) =>
        CreateJobAsync(printer, name, PrintJobStatus.Queued, queuePosition);

    private async Task<PrintJob> CreateJobAsync(
        Printer printer,
        string name,
        PrintJobStatus status,
        int queuePosition = 0)
    {
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            AssignedPrinterId = printer.Id,
            Status = status,
            Priority = 0,
            QueuePosition = queuePosition,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };

        _db.PrintJobs.Add(job);
        await _db.SaveChangesAsync();
        return job;
    }

    private static (Mock<IHubContext<PrinterHub>> Hub, Mock<IClientProxy> Proxy) CreateHubContextMockWithProxy()
    {
        Mock<IClientProxy> proxy = new();
        proxy.Setup(x => x.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        Mock<IHubClients> clients = new();
        clients.Setup(x => x.Group(It.IsAny<string>())).Returns(proxy.Object);

        Mock<IHubContext<PrinterHub>> hub = new();
        hub.Setup(x => x.Clients).Returns(clients.Object);
        return (hub, proxy);
    }

    private static bool MatchesStatusEvent(
        object?[] args,
        Guid printerId,
        string expectedState,
        int expectedQueueDepth,
        string? gateName = null,
        bool? gatePassed = null,
        string? gateMessageFragment = null)
    {
        if (args.Length != 1)
        {
            return false;
        }

        AutoDispatchStatusDto? status = args[0] as AutoDispatchStatusDto;
        if (status is null)
        {
            return false;
        }

        if (status.PrinterId != printerId || status.State != expectedState || status.QueueDepth != expectedQueueDepth)
        {
            return false;
        }

        if (gateName is null)
        {
            return true;
        }

        ReadyGateCheckDto? gate = status.ReadyGateChecks.FirstOrDefault(check => check.Name == gateName);
        if (gate is null)
        {
            return false;
        }

        if (gatePassed.HasValue && gate.Passed != gatePassed.Value)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(gateMessageFragment) && !gate.Message.Contains(gateMessageFragment, StringComparison.Ordinal))
        {
            return false;
        }

        return true;
    }
}
