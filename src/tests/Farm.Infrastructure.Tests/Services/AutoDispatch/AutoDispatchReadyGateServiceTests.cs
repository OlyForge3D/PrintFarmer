using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Services.Webhooks;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Farm.Infrastructure.Tests.Services.AutoDispatch;

public sealed class AutoDispatchReadyGateServiceTests : IDisposable
{
    private const string AutoDispatchStateChangedEventName = "autodispatchstatechanged";
    private const string AutoDispatchPendingWebhookEventName = "printer.autodispatch_pending";
    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;

    public AutoDispatchReadyGateServiceTests()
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
                AutoDispatchStateChangedEventName,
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
        webhookService.Verify(service => service.Enqueue(AutoDispatchPendingWebhookEventName, It.IsAny<object>()), Times.Once);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task MarkReadyAsync_WhenFilamentIsUnknown_DispatchesExactJobWithoutOverride()
    {
        Printer printer = await CreatePrinterAsync();
        printer.DispatchState = new PrinterDispatchState { PrinterId = printer.Id, AutoDispatchState = AutoDispatchState.PendingReady };
        await _db.SaveChangesAsync();

        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);

        var (hubContext, clientProxy) = CreateHubContextMockWithProxy();
        Mock<IAutoDispatchTrigger> dispatchTrigger = new();
        Mock<IJobDispatchService> jobDispatchService = new();
        jobDispatchService
            .Setup(service => service.DispatchBedClearConfirmedJobAsync(
                queuedJob.Id,
                printer.Id,
                "32e94992-fc1b-46dc-83d8-25ae8782985a",
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization>(authorization => !authorization.OverrideApproved),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(AcceptedDispatch(queuedJob.Id, printer.Id));
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchTrigger: dispatchTrigger.Object,
            jobDispatchService: jobDispatchService.Object);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(
            printer.Id,
            printer.DispatchState.RowVersion ?? [],
            confirmFilamentOverride: false,
            actorSubject: "32e94992-fc1b-46dc-83d8-25ae8782985a",
            expectedOverrideJobVersion: null);

        result.NextJob.Should().NotBeNull();
        result.NextJob!.Id.Should().Be(queuedJob.Id);
        result.FilamentCheck.Should().NotBeNull();
        result.FilamentCheck!.Sufficient.Should().BeFalse();
        result.FilamentCheck.Outcome.Should().Be(FilamentCheckOutcome.Unknown);
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        result.DispatchInitiated.Should().BeTrue();

        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                AutoDispatchStateChangedEventName,
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
        jobDispatchService.VerifyAll();
    }

    [Fact]
    public async Task MarkReadyAsync_WhenPrinterIsBedPreConfirmedWithQueuedJob_DispatchesExactJob()
    {
        Printer printer = await CreatePrinterAsync();
        LoadSpool(printer, 42);
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            BedPreConfirmed = true,
        };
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
                It.IsAny<string>(),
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

        AutoDispatchReadyResult result = await service.MarkReadyAsync(
            printer.Id,
            printer.DispatchState.RowVersion ?? []);

        result.DispatchInitiated.Should().BeTrue();
        result.NextJob.Should().NotBeNull();
        result.NextJob!.Id.Should().Be(queuedJob.Id);

        clientProxy.Verify(
            proxy => proxy.SendCoreAsync(
                AutoDispatchStateChangedEventName,
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
        dispatchTrigger.Verify(trigger => trigger.NotifyJobQueued(It.IsAny<Guid>()), Times.Never);
        jobDispatchService.VerifyAll();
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
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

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
                AutoDispatchStateChangedEventName,
                It.Is<object?[]>(args => MatchesStatusEvent(
                    args,
                    printer.Id,
                    nameof(AutoDispatchState.PendingReady),
                    1)),
                It.IsAny<CancellationToken>()),
            Times.Once);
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
    public async Task GetStatusAsync_WhenQueuedJobsExistAndPersistedStateIsNone_CanonicalizesPendingReady()
    {
        Printer printer = await CreatePrinterAsync();
        await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.State.Should().Be(nameof(AutoDispatchState.PendingReady));
        status.AttentionMessage.Should().Be("Print completed. 1 queued job is blocked until you clear the bed and confirm ready. Once confirmed, the next queued job will start automatically.");
        status.ReadyGateChecks.Should().Contain(check =>
            check.Name == "Bed Clear Confirmed"
            && !check.Passed
            && check.Message.Contains("Waiting for operator"));
    }

    [Fact]
    public async Task CancelAutoAsync_WhenQueuedJobsRemain_SuppressesPendingReadyUntilRearmed()
    {
        Printer printer = await CreatePrinterAsync();
        await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);

        var (hubContext, _) = CreateHubContextMockWithProxy();
        AutoDispatchService service = new(
            _db,
            hubContext.Object,
            NullLogger<AutoDispatchService>.Instance);

        await service.TransitionToPendingReadyAsync(printer.Id);

        AutoDispatchStatusDto cancelledStatus = await service.CancelAutoAsync(printer.Id);
        AutoDispatchStatusDto refreshedStatus = await service.GetStatusAsync(printer.Id);
        Printer persistedPrinter = await _db.Printers.Include(p => p.DispatchState).SingleAsync(p => p.Id == printer.Id);

        cancelledStatus.State.Should().Be(nameof(AutoDispatchState.None));
        refreshedStatus.State.Should().Be(nameof(AutoDispatchState.None));
        refreshedStatus.ReadyGateChecks.Should().Contain(check =>
            check.Name == "Bed Clear Confirmed"
            && check.Passed
            && check.Message == "No confirmation needed yet");
        persistedPrinter.DispatchState!.AutoDispatchState.Should().Be(AutoDispatchState.Dismissed);
    }

    [Fact]
    public async Task MarkPreClearAsync_WhenQueuedJobMaterialMismatches_DoesNotReportBlockedAttention()
    {
        // Issue #3947: a known mismatch is advisory, so pre-clear is not withheld.
        Printer printer = await CreatePrinterAsync();
        LoadSpool(printer, 42);
        PrintJob queuedJob = await CreateQueuedJobAsync(printer, "queued-job-1", queuePosition: 1);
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
        (status.AttentionMessage ?? string.Empty).Should().NotContain("blocked until you clear the bed and confirm ready");
        dispatchTrigger.Verify(
            trigger => trigger.NotifyJobQueued(printer.Id),
            Times.Once);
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

    private void LoadSpool(Printer printer, int spoolId) =>
        _db.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder 1",
            Index = 0,
            IsPrimary = true,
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
            Name = "AutoDispatch Ready Gate Test Printer",
            ServerUrl = $"http://autodispatch-ready-gate-test-{Guid.NewGuid():N}.local",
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

    private async Task<PrintJob> CreateQueuedJobAsync(Printer printer, string name, int queuePosition)
    {
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            AssignedPrinterId = printer.Id,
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
