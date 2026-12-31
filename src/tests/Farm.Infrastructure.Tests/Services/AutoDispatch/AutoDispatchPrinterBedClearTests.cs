using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Tests.Services.Printers;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.AutoDispatch;

/// <summary>
/// Covers the printer-level "Mark bed clear" confirmation that is not tied to a queued job.
/// </summary>
public sealed class AutoDispatchPrinterBedClearTests : IDisposable
{
    private const string Operator = "operator-1";

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly Mock<IPrinterStatusSnapshotReader> _status = new();

    public AutoDispatchPrinterBedClearTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();
        TestSqlitePragmaEnforcer.EnsureForeignKeysEnabled(_connection);
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Mark_FreshCompleteTelemetry_RecordsConfirmationVisibleToStatus()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        AutoDispatchService service = CreateService();

        PrinterBedClearStatusDto marked = await service.MarkPrinterBedClearAsync(printer.Id, Operator);

        marked.Confirmed.Should().BeTrue();
        marked.DispatchInitiated.Should().BeFalse();
        BedClearEvaluation stored = await _db.BedClearEvaluations.SingleAsync();
        stored.ConfirmsPrinterBedClear.Should().BeTrue();
        stored.PrintJobId.Should().BeNull();
        stored.AcknowledgedBySubject.Should().Be(Operator);

        PrinterBedClearStatusDto status = await service.GetPrinterBedClearStatusAsync(printer.Id);
        status.Confirmed.Should().BeTrue();
        status.ConfirmationId.Should().Be(stored.Id);
    }

    [Theory]
    [InlineData(false, BedClearEvaluationState.Complete, BedClearEvaluationReasons.NoCameraAttached)]
    [InlineData(true, BedClearEvaluationState.Pending, null)]
    public async Task Mark_RecordsEvidenceOnlyWhenPrinterHasCamera(
        bool hasCamera,
        BedClearEvaluationState expectedState,
        string? expectedReason)
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        if (hasCamera)
        {
            var camera = new Camera { Id = Guid.NewGuid(), Name = "Bed camera", CameraType = CameraType.Bed };
            _db.Add(camera);
            _db.Add(new CameraPrinter { PrinterId = printer.Id, CameraId = camera.Id, IsPrimary = true });
            await _db.SaveChangesAsync();
        }
        SetSnapshot(printer.Id, online: true, state: "Complete");
        AutoDispatchService service = CreateService();

        await service.MarkPrinterBedClearAsync(printer.Id, Operator);

        BedClearEvaluation stored = await _db.BedClearEvaluations.SingleAsync();
        stored.State.Should().Be(expectedState);
        stored.ReasonCode.Should().Be(expectedReason);
        stored.ConfirmsPrinterBedClear.Should().BeTrue();
        (await service.GetPrinterBedClearStatusAsync(printer.Id)).Confirmed.Should().BeTrue();
    }

    [Fact]
    public async Task Status_AfterStateEpochChanges_IsNoLongerConfirmed()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        AutoDispatchService service = CreateService();
        await service.MarkPrinterBedClearAsync(printer.Id, Operator);

        SetSnapshot(printer.Id, online: true, state: "Complete", epochStartedAtUtc: DateTime.UtcNow.AddSeconds(1));

        (await service.GetPrinterBedClearStatusAsync(printer.Id)).Confirmed.Should().BeFalse();
    }

    [Fact]
    public async Task Status_RejectedConfirmation_LogsReasonOncePerChange()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        var logger = new CapturingLogger<AutoDispatchService>();
        AutoDispatchService service = CreateService(logger: logger);
        await service.MarkPrinterBedClearAsync(printer.Id, Operator);
        await Task.Delay(TimeSpan.FromMilliseconds(20));
        SetSnapshot(printer.Id, online: true, state: "Complete", epochStartedAtUtc: DateTime.UtcNow);

        (await service.GetPrinterBedClearStatusAsync(printer.Id)).Confirmed.Should().BeFalse();
        (await service.GetPrinterBedClearStatusAsync(printer.Id)).Confirmed.Should().BeFalse();

        CapturedLogEntry rejection = logger.Entries
            .Single(entry => entry.Message.StartsWith("BedClearConfirmationRejected", StringComparison.Ordinal));
        rejection.Fields["BedClearRejectionReason"].Should().Be(BedClearRejectionReasons.EpochReset);
        rejection.Fields["PrinterId"].Should().Be(printer.Id);
        rejection.Fields["DiagnosticContext"].Should().Be(BedClearConfirmationDiagnostics.BedClearStatusContext);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetStatusAsync_QueuedAfterEmptyReady_HonorsClearanceWithoutAuthorizingStart(bool persistPending)
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        printer.DispatchState!.AutoDispatchState = AutoDispatchState.PendingReady;
        PrintJob finished = AddQueuedJob(printer.Id);
        finished.Status = PrintJobStatus.Completed;
        finished.ActualStartTime = DateTime.UtcNow.AddHours(-1);
        finished.ActualEndTime = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        SetSnapshot(printer.Id, online: true, state: "Complete");
        AutoDispatchService service = CreateService();
        await service.MarkReadyAsync(printer.Id, printer.DispatchState.RowVersion!, false, Operator, null);

        PrintJob later = AddQueuedJob(printer.Id);
        await _db.SaveChangesAsync();
        if (persistPending)
        {
            await service.TransitionToPendingReadyAsync(printer.Id);
        }

        _db.ChangeTracker.Clear();
        AutoDispatchStatusDto detail = await service.GetStatusAsync(printer.Id);
        AutoDispatchStatusDto fleet = (await service.GetAllStatusAsync()).Printers.Single();
        foreach (AutoDispatchStatusDto status in new[] { detail, fleet })
        {
            status.NextJobId.Should().Be(later.Id);
            status.State.Should().Be(nameof(AutoDispatchState.None));
            status.IsReady.Should().BeFalse();
            status.BedPreConfirmed.Should().BeFalse();
            status.ReadyGateChecks.Single(check => check.Name == "Bed Clear Confirmed").Passed.Should().BeTrue();
            status.AttentionMessage.Should().BeNull();
        }

        PrinterDispatchState stored = await _db.PrinterDispatchStates.SingleAsync();
        stored.AutoDispatchState.Should().Be(persistPending ? AutoDispatchState.PendingReady : AutoDispatchState.None);
        stored.BedPreConfirmed.Should().BeFalse();
        (await _db.PrintJobs.SingleAsync(job => job.Id == later.Id)).Status.Should().Be(PrintJobStatus.Queued);
        (await _db.BedClearEvaluations.SingleAsync()).ConfirmedAfterPrintJobId.Should().Be(finished.Id);

        SetSnapshot(printer.Id, online: true, state: "Complete", epochStartedAtUtc: DateTime.UtcNow);
        (await service.GetStatusAsync(printer.Id)).State.Should().Be(nameof(AutoDispatchState.PendingReady));
        (await service.GetAllStatusAsync()).Printers.Single().ReadyGateChecks
            .Single(check => check.Name == "Bed Clear Confirmed").Passed.Should().BeFalse();
    }

    [Fact]
    public async Task GetAllStatusAsync_ClearanceLookupFails_KeepsInferredWarningAndQueue()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        Printer other = await SeedPrinterAsync(autoDispatchEnabled: true);
        PrintJob waiting = AddQueuedJob(printer.Id);
        await _db.SaveChangesAsync();
        _status.Setup(reader => reader.GetStatusSnapshot(printer.Id))
            .Throws(new InvalidOperationException("Snapshot unavailable"));

        AutoDispatchGlobalStatusDto fleet = await CreateService().GetAllStatusAsync();

        fleet.Printers.Single(status => status.PrinterId == other.Id).State.Should().Be(nameof(AutoDispatchState.None));
        AutoDispatchStatusDto affected = fleet.Printers.Single(status => status.PrinterId == printer.Id);
        affected.QueueDepth.Should().Be(1);
        affected.NextJobId.Should().Be(waiting.Id);
        affected.State.Should().Be(nameof(AutoDispatchState.PendingReady));
        affected.ReadyGateChecks.Single(check => check.Name == "Bed Clear Confirmed").Passed.Should().BeFalse();
        affected.AttentionMessage.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [InlineData(DispatchRecoveryService.TransitionAccepted, true)]
    [InlineData(DispatchRecoveryService.TransitionRejectedStale, false)]
    public async Task GetStatusAsync_OnlyAcceptedRecoveryResetsPriorClearanceInSameEpoch(string transition, bool reset)
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        AutoDispatchService service = CreateService();
        await service.MarkPrinterBedClearAsync(printer.Id, Operator);
        PrintJob job = AddQueuedJob(printer.Id);
        job.Copies = 2;
        job.CompletedCopies = 1;
        job.BlockedReasonCode = JobBlockedReasonCode.OperatorRecoveryRequired;
        printer.DispatchState!.AutoDispatchState = AutoDispatchState.PendingReady;
        _db.DispatchRecoveryJournalEntries.Add(new DispatchRecoveryJournalEntry
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            PrintJobId = job.Id,
            DispatchAttemptId = Guid.NewGuid(),
            Transition = transition,
            ServerRecordedAtUtc = DateTime.UtcNow,
            AssertionVersion = 2,
            PhysicalCheckConfirmed = true,
        });
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.State.Should().Be(reset ? nameof(AutoDispatchState.PendingReady) : nameof(AutoDispatchState.None));
        status.ReadyGateChecks.Single(check => check.Name == "Bed Clear Confirmed").Passed.Should().Be(!reset);
        (await service.GetPrinterBedClearStatusAsync(printer.Id)).Confirmed.Should().Be(!reset);

        (await _db.PrintJobs.SingleAsync()).Status = PrintJobStatus.Cancelled;
        await _db.SaveChangesAsync();
        await service.MarkPrinterBedClearAsync(printer.Id, Operator);
        (await service.GetPrinterBedClearStatusAsync(printer.Id)).Confirmed.Should().BeTrue();
        (await service.GetStatusAsync(printer.Id)).State.Should().Be(nameof(AutoDispatchState.None));
    }

    [Fact]
    public async Task GetStatusAsync_NewerFinishedPrint_RequiresAnotherConfirmationEvenInSameEpoch()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        AutoDispatchService service = CreateService();
        await service.MarkPrinterBedClearAsync(printer.Id, Operator);
        PrintJob finished = AddQueuedJob(printer.Id);
        finished.Status = PrintJobStatus.Completed;
        finished.ActualStartTime = DateTime.UtcNow.AddMinutes(-1);
        finished.ActualEndTime = DateTime.UtcNow;
        AddQueuedJob(printer.Id);
        await _db.SaveChangesAsync();

        AutoDispatchStatusDto status = await service.GetStatusAsync(printer.Id);

        status.State.Should().Be(nameof(AutoDispatchState.PendingReady));
        status.ReadyGateChecks.Single(check => check.Name == "Bed Clear Confirmed").Passed.Should().BeFalse();
    }

    [Theory]
    [InlineData(false, "Complete")]
    [InlineData(true, "Idle")]
    public async Task Mark_PrinterNotOnlineAndComplete_IsRejected(bool online, string state)
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online, state);

        Func<Task> act = () => CreateService().MarkPrinterBedClearAsync(printer.Id, Operator);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*must be online with fresh telemetry reporting Complete*");
        (await _db.BedClearEvaluations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Mark_NoTelemetry_IsRejected()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);

        Func<Task> act = () => CreateService().MarkPrinterBedClearAsync(printer.Id, Operator);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*fresh telemetry reporting Complete*");
    }

    [Fact]
    public async Task Mark_SystemActor_IsRejected()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");

        Func<Task> act = () => CreateService().MarkPrinterBedClearAsync(printer.Id, "system:auto-dispatch");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Only an operator can confirm that a printer bed is clear.");
    }

    [Fact]
    public async Task Mark_JobOccupiesPrinter_IsRejected()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        _db.PrintJobs.Add(new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "printing-job",
            AssignedPrinterId = printer.Id,
            Status = PrintJobStatus.Printing,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();

        Func<Task> act = () => CreateService().MarkPrinterBedClearAsync(printer.Id, Operator);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Cannot mark the bed clear while a job occupies printer*");
    }

    [Theory]
    [InlineData(AutoDispatchState.PendingReady, false, JobKind.Standard)]
    [InlineData(AutoDispatchState.Ready, false, JobKind.Standard)]
    [InlineData(AutoDispatchState.None, true, JobKind.Standard)]
    [InlineData(AutoDispatchState.PendingReady, false, JobKind.FilamentCalibration)]
    public async Task Mark_AutoDispatchOff_RetiresLeftoverReadyPromptWithoutStartingJob(
        AutoDispatchState storedState,
        bool bedPreConfirmed,
        JobKind jobKind)
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        printer.DispatchState!.AutoDispatchState = storedState;
        printer.DispatchState.BedPreConfirmed = bedPreConfirmed;
        PrintJob queued = AddQueuedJob(printer.Id);
        queued.JobKind = jobKind;
        await _db.SaveChangesAsync();
        SetSnapshot(printer.Id, online: true, state: "Complete");
        Mock<IClientProxy> proxy = new();
        AutoDispatchService service = CreateService(proxy);

        PrinterBedClearStatusDto marked = await service.MarkPrinterBedClearAsync(printer.Id, Operator);

        marked.Confirmed.Should().BeTrue();
        marked.DispatchInitiated.Should().BeFalse();
        (await _db.BedClearEvaluations.SingleAsync()).ConfirmsPrinterBedClear.Should().BeTrue();
        (await _db.QueueDispatchOutbox.AnyAsync(e =>
            e.EventType == Farm.Infrastructure.Services.Queue.BedClearAcknowledgementService.BackendStartCommandEventType))
            .Should().BeFalse();
        PrinterDispatchState persisted = await _db.PrinterDispatchStates.AsNoTracking()
            .SingleAsync(state => state.PrinterId == printer.Id);
        persisted.AutoDispatchState.Should().Be(AutoDispatchState.None);
        persisted.BedPreConfirmed.Should().BeFalse();
        (await _db.PrintJobs.AsNoTracking().SingleAsync(job => job.Id == queued.Id)).Status
            .Should().Be(PrintJobStatus.Queued);
        (await service.GetStatusAsync(printer.Id)).State.Should().Be(nameof(AutoDispatchState.None));
        proxy.Verify(
            p => p.SendCoreAsync(
                AutoDispatchService.AutoDispatchStateChangedEventName,
                It.Is<object?[]>(args =>
                    args.Length == 1 &&
                    args[0] is AutoDispatchStatusDto &&
                    ((AutoDispatchStatusDto)args[0]!).State == nameof(AutoDispatchState.None)),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task Mark_AutoDispatchOn_LeavesReadyPromptForTheDispatchWorkflow()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        printer.DispatchState!.AutoDispatchState = AutoDispatchState.PendingReady;
        await _db.SaveChangesAsync();
        SetSnapshot(printer.Id, online: true, state: "Complete");
        Mock<IClientProxy> proxy = new();

        await CreateService(proxy).MarkPrinterBedClearAsync(printer.Id, Operator);

        (await _db.PrinterDispatchStates.AsNoTracking().SingleAsync(state => state.PrinterId == printer.Id))
            .AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        proxy.Verify(
            p => p.SendCoreAsync(
                AutoDispatchService.AutoDispatchStateChangedEventName,
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task MarkAndStatus_UnknownPrinter_ThrowKeyNotFound()
    {
        AutoDispatchService service = CreateService();

        await FluentActions.Invoking(() => service.MarkPrinterBedClearAsync(Guid.NewGuid(), Operator))
            .Should().ThrowAsync<KeyNotFoundException>();
        await FluentActions.Invoking(() => service.GetPrinterBedClearStatusAsync(Guid.NewGuid()))
            .Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task Mark_Recorded_LogsRequestWithPrinterBackendAndModel()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        var logger = new CapturingLogger<AutoDispatchService>();

        PrinterBedClearStatusDto marked = await CreateService(logger: logger)
            .MarkPrinterBedClearAsync(printer.Id, Operator);

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Level.Should().Be(LogLevel.Information);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Recorded);
        entry.Fields["BedClearMarkReason"].Should().BeNull();
        entry.Fields["PrinterId"].Should().Be(printer.Id);
        entry.Fields["PrinterName"].Should().Be(printer.Name);
        entry.Fields["PrinterBackend"].Should().Be(PrinterBackend.Moonraker);
        entry.Fields["PrinterModel"].Should().Be("Bed Clear Model");
        entry.Fields["ActorSubject"].Should().Be(Operator);
        entry.Fields["ConfirmationId"].Should().Be(marked.ConfirmationId);
    }

    [Fact]
    public async Task Mark_RejectedTelemetry_LogsEvaluatedSnapshotAndKeepsException()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        DateTime now = DateTime.UtcNow;
        // Telemetry turns Complete right after the request evaluated it: the log must show what
        // decided the rejection, not a later read.
        _status.SetupSequence(reader => reader.GetStatusSnapshot(printer.Id))
            .Returns(new PrinterStatusSnapshot(new PrinterStatusDto(printer.Id, true, "Printing"), now, now, "test", now.AddMinutes(-5)))
            .Returns(new PrinterStatusSnapshot(new PrinterStatusDto(printer.Id, true, "Complete"), now, now, "test", now));
        var logger = new CapturingLogger<AutoDispatchService>();

        await FluentActions.Invoking(() => CreateService(logger: logger).MarkPrinterBedClearAsync(printer.Id, Operator))
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*fresh telemetry reporting Complete*");

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Rejected);
        entry.Fields["BedClearMarkReason"].Should().Be(BedClearMarkReasons.TelemetryNotFreshComplete);
        entry.Fields["ObservedState"].Should().Be("Printing");
        entry.Fields["PrinterBackend"].Should().Be(PrinterBackend.Moonraker);
        entry.Fields["PrinterModel"].Should().Be("Bed Clear Model");
        entry.Fields["ConfirmationId"].Should().BeNull();
    }

    [Fact]
    public async Task Mark_RejectedSystemActor_LogsNotOperator()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        var logger = new CapturingLogger<AutoDispatchService>();

        await FluentActions.Invoking(() => CreateService(logger: logger)
                .MarkPrinterBedClearAsync(printer.Id, "system:auto-dispatch"))
            .Should().ThrowAsync<InvalidOperationException>();

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Rejected);
        entry.Fields["BedClearMarkReason"].Should().Be(BedClearMarkReasons.NotOperator);
        entry.Fields["ActorSubject"].Should().Be("system:auto-dispatch");
    }

    [Fact]
    public async Task Mark_RejectedOccupyingJob_LogsJobOccupiesPrinter()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        _db.PrintJobs.Add(new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "printing-job",
            AssignedPrinterId = printer.Id,
            Status = PrintJobStatus.Printing,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });
        await _db.SaveChangesAsync();
        var logger = new CapturingLogger<AutoDispatchService>();

        await FluentActions.Invoking(() => CreateService(logger: logger).MarkPrinterBedClearAsync(printer.Id, Operator))
            .Should().ThrowAsync<InvalidOperationException>();

        SingleMarkRequest(logger).Fields["BedClearMarkReason"].Should().Be(BedClearMarkReasons.JobOccupiesPrinter);
    }

    [Fact]
    public async Task Mark_UnknownPrinter_LogsPrinterNotFound()
    {
        Guid printerId = Guid.NewGuid();
        var logger = new CapturingLogger<AutoDispatchService>();

        await FluentActions.Invoking(() => CreateService(logger: logger).MarkPrinterBedClearAsync(printerId, Operator))
            .Should().ThrowAsync<KeyNotFoundException>();

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Rejected);
        entry.Fields["BedClearMarkReason"].Should().Be(BedClearMarkReasons.PrinterNotFound);
        entry.Fields["PrinterId"].Should().Be(printerId);
        entry.Fields["PrinterBackend"].Should().BeNull();
    }

    [Fact]
    public async Task Mark_UnexpectedFailure_LogsFailedAndRethrowsOriginalException()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        _status.Setup(reader => reader.GetStatusSnapshot(printer.Id))
            .Throws(new TimeoutException("status cache unavailable"));
        var logger = new CapturingLogger<AutoDispatchService>();

        await FluentActions.Invoking(() => CreateService(logger: logger).MarkPrinterBedClearAsync(printer.Id, Operator))
            .Should().ThrowAsync<TimeoutException>()
            .WithMessage("status cache unavailable");

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Failed);
        entry.Fields["BedClearMarkReason"].Should().Be(nameof(TimeoutException));
        entry.Fields["PrinterBackend"].Should().Be(PrinterBackend.Moonraker);
        (await _db.BedClearEvaluations.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task Mark_CancelledAfterRecording_KeepsResultAndLogsRecorded()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        using var cancellation = new CancellationTokenSource();
        var logger = new CancelOnMessageLogger("[AutoDispatchReadyGate] Operator", cancellation);

        PrinterBedClearStatusDto marked = await CreateService(logger: logger)
            .MarkPrinterBedClearAsync(printer.Id, Operator, cancellation.Token);

        cancellation.IsCancellationRequested.Should().BeTrue();
        marked.Confirmed.Should().BeTrue();
        CapturedLogEntry entry = SingleMarkRequest(logger.Inner);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Recorded);
        entry.Fields["PrinterModel"].Should().Be("Bed Clear Model");
        entry.Fields["ConfirmationId"].Should().Be(marked.ConfirmationId);
    }

    [Fact]
    public async Task Mark_CallerCancelled_LogsCancelledAndRethrows()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: true);
        SetSnapshot(printer.Id, online: true, state: "Complete");
        var logger = new CapturingLogger<AutoDispatchService>();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await FluentActions.Invoking(() => CreateService(logger: logger)
                .MarkPrinterBedClearAsync(printer.Id, Operator, cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Cancelled);
        entry.Fields["BedClearMarkReason"].Should().BeNull();
        entry.Fields["PrinterBackend"].Should().Be(PrinterBackend.Moonraker);
    }

    /// <summary>Cancels a token when a matching message is logged, then records like <see cref="CapturingLogger{T}"/>.</summary>
    private sealed class CancelOnMessageLogger(string messagePrefix, CancellationTokenSource cancellation)
        : ILogger<AutoDispatchService>
    {
        public CapturingLogger<AutoDispatchService> Inner { get; } = new();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Inner.Log(logLevel, eventId, state, exception, formatter);
            if (formatter(state, exception).StartsWith(messagePrefix, StringComparison.Ordinal))
            {
                cancellation.Cancel();
            }
        }
    }

    [Fact]
    public async Task Mark_FailureAfterRecording_LogsRecordedOnlyAndKeepsException()
    {
        Printer printer = await SeedPrinterAsync(autoDispatchEnabled: false);
        printer.DispatchState!.AutoDispatchState = AutoDispatchState.PendingReady;
        await _db.SaveChangesAsync();
        SetSnapshot(printer.Id, online: true, state: "Complete");
        Mock<IClientProxy> proxy = new();
        var logger = new CapturingLogger<AutoDispatchService>();
        AutoDispatchService service = CreateService(proxy, logger);
        // Retiring the leftover ready prompt broadcasts after the confirmation is committed.
        proxy.Setup(value => value.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("hub unavailable"));

        await FluentActions.Invoking(() => service.MarkPrinterBedClearAsync(printer.Id, Operator))
            .Should().ThrowAsync<IOException>()
            .WithMessage("hub unavailable");

        CapturedLogEntry entry = SingleMarkRequest(logger);
        entry.Fields["BedClearMarkOutcome"].Should().Be(BedClearMarkOutcomes.Recorded);
        entry.Fields["ConfirmationId"].Should().Be((await _db.BedClearEvaluations.SingleAsync()).Id);
    }

    private static CapturedLogEntry SingleMarkRequest(CapturingLogger<AutoDispatchService> logger) =>
        logger.Entries.Single(entry => entry.Fields.ContainsKey("BedClearMarkOutcome"));

    private void SetSnapshot(Guid printerId, bool online, string state, DateTime? epochStartedAtUtc = null)
    {
        DateTime now = DateTime.UtcNow;
        _status.Setup(reader => reader.GetStatusSnapshot(printerId))
            .Returns(new PrinterStatusSnapshot(
                new PrinterStatusDto(printerId, online, state),
                now,
                now,
                "test",
                epochStartedAtUtc ?? now.AddMinutes(-5)));
    }

    private PrintJob AddQueuedJob(Guid printerId)
    {
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = "queued-job",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Queued,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        _db.PrintJobs.Add(job);
        return job;
    }

    private AutoDispatchService CreateService(
        Mock<IClientProxy>? proxy = null,
        ILogger<AutoDispatchService>? logger = null)
    {
        proxy ??= new Mock<IClientProxy>();
        proxy.Setup(value => value.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        Mock<IHubClients> clients = new();
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(proxy.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.Setup(value => value.Clients).Returns(clients.Object);
        return new AutoDispatchService(
            _db,
            hub.Object,
            logger ?? NullLogger<AutoDispatchService>.Instance,
            statusReader: _status.Object);
    }

    private async Task<Printer> SeedPrinterAsync(bool autoDispatchEnabled)
    {
        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = $"Bed Clear Manufacturer {Guid.NewGuid():N}" };
        PrinterModel model = new() { Id = Guid.NewGuid(), Name = "Bed Clear Model", ManufacturerId = manufacturer.Id };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = $"bed-clear-printer-{Guid.NewGuid():N}",
            ServerUrl = $"http://bed-clear-{Guid.NewGuid():N}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            AutoDispatchEnabled = autoDispatchEnabled,
            IsEnabled = true,
            IsAvailable = true,
        };
        _db.AddRange(manufacturer, model, printer);
        await _db.SaveChangesAsync();
        printer.DispatchState = new PrinterDispatchState { PrinterId = printer.Id };
        await _db.SaveChangesAsync();
        return printer;
    }
}
