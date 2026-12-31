using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Tests.Services.Printers;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Farm.Infrastructure.Tests.Services.Queue;

/// <summary>
/// Diagnostics for printer-level bed-clear confirmations: each rejected confirmation names the
/// single fence that rejected it, and the diagnosis never changes validity.
/// </summary>
public sealed class PrinterBedClearConfirmationDiagnosticsTests : IDisposable
{
    private const string Operator = "operator-1";

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly DateTime _now = DateTime.UtcNow;

    public PrinterBedClearConfirmationDiagnosticsTests()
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
    public async Task Baseline_ConfirmationAfterLatestPrintWithinEpoch_IsValid()
    {
        // Every rejection case below differs from this valid baseline by exactly one fence.
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);

        (await FindValidAsync(printerId, Snapshot(printerId, _now.AddMinutes(-25)))).Should().NotBeNull();
    }

    [Fact]
    public async Task NoSnapshot_IsDiagnosed()
    {
        Guid printerId = await SeedPrinterAsync();

        await AssertRejectedAsync(printerId, null, BedClearRejectionReasons.NoSnapshot);
    }

    [Fact]
    public async Task OfflineTelemetry_IsDiagnosed()
    {
        Guid printerId = await SeedPrinterAsync();

        await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25), online: false),
            BedClearRejectionReasons.PrinterOffline);
    }

    [Fact]
    public async Task NonCompleteTelemetry_IsDiagnosedWithObservedState()
    {
        Guid printerId = await SeedPrinterAsync();

        BedClearConfirmationDiagnosis diagnosis = await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25), state: "Finished"),
            BedClearRejectionReasons.NotComplete);

        diagnosis.ObservedState.Should().Be("Finished");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOrFutureEpoch_IsDiagnosed(bool futureEpoch)
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        DateTime? epoch = futureEpoch ? _now.AddMinutes(5) : null;

        await AssertRejectedAsync(printerId, Snapshot(printerId, epoch), BedClearRejectionReasons.NoEpoch);
    }

    [Fact]
    public async Task NoConfirmation_IsDiagnosedAsNoneRecorded()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));

        BedClearConfirmationDiagnosis diagnosis = await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            BedClearRejectionReasons.NoneRecorded);

        diagnosis.LatestTerminalJobId.Should().Be(print);
        diagnosis.ConfirmationId.Should().BeNull();
    }

    [Fact]
    public async Task NewerPrintFinishedAfterConfirmation_IsDiagnosed()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid older = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), older);
        Guid newer = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-2));

        BedClearConfirmationDiagnosis diagnosis = await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            BedClearRejectionReasons.NewerTerminalPrint);

        diagnosis.ConfirmedAfterPrintJobId.Should().Be(older);
        diagnosis.LatestTerminalJobId.Should().Be(newer);
    }

    [Fact]
    public async Task ConfirmationBoundToOtherPrintWithoutNewerFinish_IsDiagnosedAsBindingDrift()
    {
        // The latest terminal print ended before the confirmation, yet the confirmation names an
        // older print: the binding drifted, for example through a later end-time update.
        Guid printerId = await SeedPrinterAsync();
        Guid bound = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        Guid latest = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-25));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), bound);

        BedClearConfirmationDiagnosis diagnosis = await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-40)),
            BedClearRejectionReasons.TerminalBindingDrift);

        diagnosis.ConfirmedAfterPrintJobId.Should().Be(bound);
        diagnosis.LatestTerminalJobId.Should().Be(latest);
    }

    [Fact]
    public async Task ConfirmationBeforeCurrentEpoch_IsDiagnosedAsEpochReset()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        DateTime epoch = _now.AddMinutes(-5);

        BedClearConfirmationDiagnosis diagnosis = await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, epoch),
            BedClearRejectionReasons.EpochReset);

        diagnosis.EpochStartedAtUtc.Should().Be(epoch);
        diagnosis.ConfirmationAcknowledgedAtUtc.Should().BeBefore(epoch);
        diagnosis.ConfirmationAge(_now).Should().Be(TimeSpan.FromMinutes(20));
    }

    [Fact]
    public async Task AcceptedRecoveryAfterConfirmation_IsDiagnosed()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        _db.DispatchRecoveryJournalEntries.Add(new DispatchRecoveryJournalEntry
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            DispatchAttemptId = Guid.NewGuid(),
            Transition = DispatchRecoveryService.TransitionAccepted,
            ActorSubject = Operator,
            ActorRecordedAtUtc = _now.AddMinutes(-10),
            ServerRecordedAtUtc = _now.AddMinutes(-10),
            ReplayScopeHash = Guid.NewGuid().ToString("N"),
            RequestFingerprint = Guid.NewGuid().ToString("N"),
        });
        await _db.SaveChangesAsync();

        await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            BedClearRejectionReasons.Recovery);
    }

    [Fact]
    public async Task InvalidationAfterConfirmation_IsDiagnosed()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        PrinterDispatchState state = await _db.PrinterDispatchStates.SingleAsync(s => s.PrinterId == printerId);
        state.InvalidateBedClearance(_now.AddMinutes(-10));
        await _db.SaveChangesAsync();

        await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            BedClearRejectionReasons.Invalidated);
    }

    [Fact]
    public async Task SystemActorConfirmation_IsDiagnosedAsWrongSubject()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, "system:recovery", _now.AddMinutes(-20), print);

        await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            BedClearRejectionReasons.WrongSubject);
    }

    [Fact]
    public async Task FutureConfirmation_IsDiagnosed()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(5), print);

        await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            BedClearRejectionReasons.FutureConfirmation);
    }

    [Fact]
    public async Task BindingDriftWithEpochReset_ReportsBindingDriftFirst()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid bound = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        _ = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-25));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), bound);

        await AssertRejectedAsync(
            printerId,
            Snapshot(printerId, _now.AddMinutes(-5)),
            BedClearRejectionReasons.TerminalBindingDrift);
    }

    [Fact]
    public async Task OlderValidConfirmation_StillAuthorizes_WhenNewerOneIsInvalid()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        await SeedConfirmationAsync(printerId, "system:recovery", _now.AddMinutes(-10), print);

        BedClearEvaluation? valid = await FindValidAsync(printerId, Snapshot(printerId, _now.AddMinutes(-25)));

        valid.Should().NotBeNull();
        valid!.AcknowledgedBySubject.Should().Be(Operator);
    }

    [Fact]
    public async Task DiagnosingAValidConfirmation_IsUnclassified()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);

        BedClearConfirmationDiagnosis diagnosis = await PrinterBedClearConfirmation.DiagnoseRejectionAsync(
            _db,
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            _now,
            CancellationToken.None);

        diagnosis.ReasonCode.Should().Be(BedClearRejectionReasons.Unclassified);
    }

    [Fact]
    public async Task DiagnoseAndLog_LogsPrinterBackendModelAndConfirmationTimes()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        DateTime epoch = _now.AddMinutes(-5);
        var jobId = Guid.NewGuid();
        var logger = new CapturingLogger<PrinterBedClearConfirmationDiagnosticsTests>();

        string reason = await BedClearConfirmationDiagnostics.DiagnoseAndLogAsync(
            _db,
            logger,
            printerId,
            Snapshot(printerId, epoch),
            _now,
            BedClearConfirmationDiagnostics.DispatchClaimContext,
            jobId,
            "manual",
            logOnlyOnChange: false,
            CancellationToken.None);

        reason.Should().Be(BedClearRejectionReasons.EpochReset);
        CapturedLogEntry entry = logger.Entries.Single();
        entry.Level.Should().Be(LogLevel.Information);
        entry.Fields["BedClearRejectionReason"].Should().Be(BedClearRejectionReasons.EpochReset);
        entry.Fields["PrinterId"].Should().Be(printerId);
        entry.Fields["PrinterBackend"].Should().Be(PrinterBackend.PrusaLink);
        entry.Fields["PrinterModel"].Should().Be("Diagnostics Model");
        entry.Fields["JobId"].Should().Be(jobId);
        entry.Fields["StartPathKind"].Should().Be("manual");
        entry.Fields["DiagnosticContext"].Should().Be(BedClearConfirmationDiagnostics.DispatchClaimContext);
        entry.Fields["EpochStartedAtUtc"].Should().Be(epoch);
        entry.Fields["ConfirmationAcknowledgedAtUtc"].Should().Be(_now.AddMinutes(-20));
        entry.Fields["ConfirmationAgeSeconds"].Should().Be(1200d);
    }

    [Fact]
    public async Task DiagnoseAndLog_PolledPath_LogsOnlyWhenDiagnosisChanges()
    {
        Guid printerId = await SeedPrinterAsync();
        Guid print = await SeedTerminalPrintAsync(printerId, _now.AddMinutes(-30));
        var logger = new CapturingLogger<PrinterBedClearConfirmationDiagnosticsTests>();

        Task<string> DiagnoseAsync(DateTime epoch) => BedClearConfirmationDiagnostics.DiagnoseAndLogAsync(
            _db,
            logger,
            printerId,
            Snapshot(printerId, epoch),
            _now,
            BedClearConfirmationDiagnostics.BedClearStatusContext,
            jobId: null,
            startPathKind: null,
            logOnlyOnChange: true,
            CancellationToken.None);

        (await DiagnoseAsync(_now.AddMinutes(-25))).Should().Be(BedClearRejectionReasons.NoneRecorded);
        (await DiagnoseAsync(_now.AddMinutes(-25))).Should().Be(BedClearRejectionReasons.NoneRecorded);
        await SeedConfirmationAsync(printerId, Operator, _now.AddMinutes(-20), print);
        (await DiagnoseAsync(_now.AddMinutes(-5))).Should().Be(BedClearRejectionReasons.EpochReset);
        (await DiagnoseAsync(_now.AddMinutes(-5))).Should().Be(BedClearRejectionReasons.EpochReset);

        logger.Entries.Select(entry => entry.Fields["BedClearRejectionReason"]).Should().Equal(
            BedClearRejectionReasons.NoneRecorded,
            BedClearRejectionReasons.EpochReset);
    }

    [Fact]
    public async Task DiagnoseAndLog_DiagnosisFailure_ReturnsDiagnosisFailedWithoutThrowing()
    {
        Guid printerId = await SeedPrinterAsync();
        AppDbContext broken;
        using (broken = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options))
        {
        }

        var logger = new CapturingLogger<PrinterBedClearConfirmationDiagnosticsTests>();

        string reason = await BedClearConfirmationDiagnostics.DiagnoseAndLogAsync(
            broken,
            logger,
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            _now,
            BedClearConfirmationDiagnostics.DispatchClaimContext,
            Guid.NewGuid(),
            "manual",
            logOnlyOnChange: false,
            CancellationToken.None);

        reason.Should().Be(BedClearRejectionReasons.DiagnosisFailed);
        logger.Entries.Single().Level.Should().Be(LogLevel.Warning);
    }

    [Fact]
    public async Task DiagnoseAndLog_Cancelled_Rethrows()
    {
        Guid printerId = await SeedPrinterAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        Func<Task> act = async () => await BedClearConfirmationDiagnostics.DiagnoseAndLogAsync(
            _db,
            NullLogger.Instance,
            printerId,
            Snapshot(printerId, _now.AddMinutes(-25)),
            _now,
            BedClearConfirmationDiagnostics.DispatchClaimContext,
            Guid.NewGuid(),
            "manual",
            logOnlyOnChange: false,
            cancelled.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private async Task<BedClearConfirmationDiagnosis> AssertRejectedAsync(
        Guid printerId,
        PrinterStatusSnapshot? snapshot,
        string expectedReason)
    {
        (await FindValidAsync(printerId, snapshot)).Should().BeNull("diagnostics must not change validity");
        BedClearConfirmationDiagnosis diagnosis = await PrinterBedClearConfirmation.DiagnoseRejectionAsync(
            _db,
            printerId,
            snapshot,
            _now,
            CancellationToken.None);
        diagnosis.ReasonCode.Should().Be(expectedReason);

        var logger = new CapturingLogger<PrinterBedClearConfirmationDiagnosticsTests>();
        string logged = await BedClearConfirmationDiagnostics.DiagnoseAndLogAsync(
            _db,
            logger,
            printerId,
            snapshot,
            _now,
            BedClearConfirmationDiagnostics.DispatchClaimContext,
            Guid.NewGuid(),
            "manual",
            logOnlyOnChange: false,
            CancellationToken.None);
        logged.Should().Be(expectedReason);
        logger.Entries.Single().Fields["BedClearRejectionReason"].Should().Be(expectedReason);
        return diagnosis;
    }

    private Task<BedClearEvaluation?> FindValidAsync(Guid printerId, PrinterStatusSnapshot? snapshot) =>
        PrinterBedClearConfirmation.FindValidAsync(_db, printerId, snapshot, _now, CancellationToken.None);

    private PrinterStatusSnapshot Snapshot(
        Guid printerId,
        DateTime? epochStartedAtUtc,
        string state = "Complete",
        bool online = true) =>
        new(new PrinterStatusDto(printerId, online, state), _now, _now, "test", epochStartedAtUtc);

    private async Task<Guid> SeedTerminalPrintAsync(Guid printerId, DateTime endedAtUtc)
    {
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "finished-print",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Completed,
            ActualStartTime = endedAtUtc.AddHours(-1),
            ActualEndTime = endedAtUtc,
            CreatedAt = endedAtUtc.AddHours(-2),
            UpdatedAt = endedAtUtc,
            QueuedAt = endedAtUtc.AddHours(-2),
        };
        _db.PrintJobs.Add(job);
        await _db.SaveChangesAsync();
        return job.Id;
    }

    private async Task SeedConfirmationAsync(
        Guid printerId,
        string actorSubject,
        DateTime acknowledgedAtUtc,
        Guid? confirmedAfterPrintJobId)
    {
        _db.BedClearEvaluations.Add(new BedClearEvaluation
        {
            Id = Guid.NewGuid(),
            PrinterId = printerId,
            AcknowledgedBySubject = actorSubject,
            AcknowledgedAtUtc = acknowledgedAtUtc,
            CreatedAtUtc = acknowledgedAtUtc,
            ConfirmsPrinterBedClear = true,
            ConfirmedAfterPrintJobId = confirmedAfterPrintJobId,
        });
        await _db.SaveChangesAsync();
    }

    private async Task<Guid> SeedPrinterAsync()
    {
        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = $"Diagnostics Manufacturer {Guid.NewGuid():N}" };
        PrinterModel model = new() { Id = Guid.NewGuid(), Name = "Diagnostics Model", ManufacturerId = manufacturer.Id };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = $"diagnostics-printer-{Guid.NewGuid():N}",
            ServerUrl = $"http://diagnostics-{Guid.NewGuid():N}.local",
            BackendPort = 80,
            Backend = (int)PrinterBackend.PrusaLink,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            IsEnabled = true,
            IsAvailable = true,
        };
        _db.AddRange(manufacturer, model, printer);
        await _db.SaveChangesAsync();
        printer.DispatchState = new PrinterDispatchState { PrinterId = printer.Id };
        await _db.SaveChangesAsync();
        return printer.Id;
    }
}
