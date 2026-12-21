using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Cameras;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.PartsInventory;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Services.StorageManagement;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Services.AutoDispatch;

/// <summary>
/// Exercises the bed-clear confirmation handoff through the real ready gate,
/// <see cref="JobDispatchService"/>, and <see cref="DispatchScorer"/>. Only the
/// printer-facing <see cref="IPrintJobManagementService"/> boundary is faked, so the
/// scorer's PendingReady availability gate is evaluated exactly as in production.
/// </summary>
public sealed class AutoDispatchBedClearReviewedDispatchTests : IDisposable
{
    private const int SpoolId = 42;
    private const string ActorSubject = "operator-bed-clear";

    private readonly SqliteConnection _connection;
    private readonly AppDbContext _db;
    private readonly Mock<IPrintJobManagementService> _management = new(MockBehavior.Strict);
    private readonly Mock<ISpoolmanService> _spoolman = new();
    private readonly Mock<IClientProxy> _proxy = new();

    public AutoDispatchBedClearReviewedDispatchTests()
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkReady_CompatibleFilament_DispatchesReviewedJobOnceWhilePendingReady(bool failEvidence)
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        if (failEvidence)
        {
            await FailEvidenceInsertsAsync();
        }

        SetupAcceptedDispatch(job, printer, expectOverride: false);
        AutoDispatchService service = CreateService();

        AutoDispatchReadyResult result = await service.MarkReadyAsync(
            printer.Id,
            printer.DispatchState!.RowVersion!.ToArray());

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        VerifyDispatchedOnce(job);
        (await _db.DispatchLogs.CountAsync()).Should().Be(1);
        if (failEvidence)
        {
            (await _db.BedClearEvaluations.CountAsync()).Should().Be(0);
            _db.ChangeTracker.Entries<BedClearEvaluation>().Should().BeEmpty();
            return;
        }

        BedClearEvaluation sample = await _db.BedClearEvaluations.SingleAsync();
        sample.PrinterId.Should().Be(printer.Id);
        sample.PrintJobId.Should().Be(job.Id);
        sample.State.Should().Be(BedClearEvaluationState.Pending);
        sample.Verdict.Should().Be(BedClearDetectorVerdict.Unknown);
        sample.Score.Should().BeNull();
        sample.IsActiveReference.Should().BeFalse();
    }

    [Fact]
    public async Task MarkReady_DispatchedJobStartingBeforeEvidenceProcessing_CompletesUnknownWithProvenance()
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        SetupAcceptedDispatch(job, printer, expectOverride: false);

        AutoDispatchReadyResult result = await CreateService().MarkReadyAsync(
            printer.Id,
            printer.DispatchState!.RowVersion!.ToArray());

        result.DispatchInitiated.Should().BeTrue();
        VerifyDispatchedOnce(job);
        BedClearEvaluation sample = await _db.BedClearEvaluations.SingleAsync();
        sample.State.Should().Be(BedClearEvaluationState.Pending);

        job.Status = PrintJobStatus.Starting;
        await _db.SaveChangesAsync();

        DateTime observedAt = DateTime.UtcNow;
        Mock<IPrinterStatusSnapshotReader> status = new(MockBehavior.Strict);
        status.Setup(reader => reader.GetStatusSnapshot(printer.Id))
            .Returns(new PrinterStatusSnapshot(
                new PrinterStatusDto(printer.Id, true, "Idle", X: 10, Y: 20, Z: 30),
                observedAt,
                observedAt,
                "test"));
        Mock<IHttpClientFactory> httpClientFactory = new(MockBehavior.Strict);
        BedClearEvaluationProcessor processor = new(
            _db,
            httpClientFactory.Object,
            Mock.Of<IStoragePathService>(),
            status.Object,
            Mock.Of<IBedClearImageHashService>(),
            NullLogger<BedClearEvaluationProcessor>.Instance);

        await processor.ProcessPendingAsync(CancellationToken.None);
        await _db.Entry(sample).ReloadAsync();

        sample.State.Should().Be(BedClearEvaluationState.Complete);
        sample.Verdict.Should().Be(BedClearDetectorVerdict.Unknown);
        sample.ReasonCode.Should().Be("printer_moved_to_dispatch");
        sample.ImageFilePath.Should().BeNull();
        httpClientFactory.VerifyNoOtherCalls();
        VerifyDispatchedOnce(job);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkReady_EmptyQueue_EvidenceFailureDoesNotPreventReady(bool failEvidence)
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        _db.PrintJobs.Remove(job);
        await _db.SaveChangesAsync();
        if (failEvidence)
        {
            await FailEvidenceInsertsAsync();
        }

        AutoDispatchReadyResult result = await CreateService().MarkReadyAsync(
            printer.Id,
            printer.DispatchState!.RowVersion!.ToArray());

        result.DispatchInitiated.Should().BeFalse();
        result.NextJob.Should().BeNull();
        _db.ChangeTracker.Clear();
        PrinterDispatchState state = await _db.PrinterDispatchStates.SingleAsync();
        state.AutoDispatchState.Should().Be(AutoDispatchState.None);
        state.BedPreConfirmed.Should().BeFalse();
        (await _db.BedClearEvaluations.CountAsync()).Should().Be(failEvidence ? 0 : 1);
        _proxy.Verify(p => p.SendCoreAsync(AutoDispatchService.AutoDispatchStateChangedEventName,
            It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), Times.Once);
        _management.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MarkReady_EmptyQueue_StaleClearanceLeavesDispatchStateUntouched()
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        _db.PrintJobs.Remove(job);
        printer.DispatchState!.InvalidateBedClearance(DateTime.UtcNow.AddMinutes(1));
        printer.DispatchState.BedPreConfirmed = true;
        await _db.SaveChangesAsync();
        PrinterDispatchState before = await _db.PrinterDispatchStates.AsNoTracking().SingleAsync();
        before.BedPreConfirmed.Should().BeTrue();
        before.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);

        Func<Task> ready = () => CreateService().MarkReadyAsync(printer.Id, before.RowVersion!);
        await ready.Should().ThrowAsync<QueueRevisionConflictException>();

        PrinterDispatchState saved = await _db.PrinterDispatchStates.AsNoTracking().SingleAsync();
        saved.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        saved.BedPreConfirmed.Should().BeTrue();
        saved.Revision.Should().Be(before.Revision);
        (await _db.BedClearEvaluations.AnyAsync()).Should().BeFalse();
        _proxy.VerifyNoOtherCalls();
    }

    private Task<int> FailEvidenceInsertsAsync() => _db.Database.ExecuteSqlRawAsync(
        """
        CREATE TRIGGER fail_bed_clear_evidence BEFORE INSERT ON BedClearEvaluations
        BEGIN SELECT RAISE(FAIL, 'Injected shadow evidence failure'); END;
        """);

    [Fact]
    public async Task MarkReady_InsufficientFilament_DispatchesReviewedJobOnceWithoutOverride()
    {
        // Issue #3947: insufficient remaining weight is advisory and never holds a standard job.
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 0);
        SetupAcceptedDispatch(job, printer, expectOverride: false);
        AutoDispatchService service = CreateService();
        byte[] reviewedDispatchVersion = printer.DispatchState!.RowVersion!.ToArray();

        AutoDispatchReadyResult result = await service.MarkReadyAsync(
            printer.Id,
            reviewedDispatchVersion);

        result.DispatchInitiated.Should().BeTrue();
        result.RequiresFilamentOverride.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        result.FilamentCheck!.Sufficient.Should().BeFalse();
        result.FilamentCheck.Outcome.Should().Be(FilamentCheckOutcome.Incompatible);
        VerifyDispatchedOnce(job);

        // Replaying the same ready confirmation after dispatch must not dispatch twice.
        Func<Task> replay = () => service.MarkReadyAsync(printer.Id, reviewedDispatchVersion);
        await replay.Should().ThrowAsync<Exception>();
        VerifyDispatchedOnce(job);
    }

    [Theory]
    [InlineData("maintenance")]
    [InlineData("not available")]
    public async Task MarkReady_InsufficientFilament_OtherAvailabilityGateStillRejects(string condition)
    {
        (Printer printer, PrintJob _) = await SeedPendingReadyAsync(remainingGrams: 0);
        AutoDispatchService service = CreateService();
        byte[] reviewedDispatchVersion = printer.DispatchState!.RowVersion!.ToArray();
        if (condition == "maintenance")
        {
            printer.InMaintenance = true;
        }
        else
        {
            printer.IsAvailable = false;
        }

        await _db.SaveChangesAsync();

        Func<Task> act = () => service.MarkReadyAsync(printer.Id, reviewedDispatchVersion);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(condition)
            .And.NotContain("waiting for bed clear confirmation");
        _management.VerifyNoOtherCalls();
        (await _db.DispatchLogs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task MarkReady_InsufficientFilament_NonFilamentCompatibilityGateStillRejects()
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 0);
        AutoDispatchService service = CreateService();
        byte[] reviewedDispatchVersion = printer.DispatchState!.RowVersion!.ToArray();
        job.RequiredNozzleDiameter = 0.8m;
        Toolhead primary = printer.Toolheads.Single(toolhead => toolhead.Index == 0);
        primary.NozzleDiameter = 0.4;
        primary.CurrentMaterial = "ASA";
        await _db.SaveChangesAsync();

        Func<Task> act = () => service.MarkReadyAsync(printer.Id, reviewedDispatchVersion);

        (await act.Should().ThrowAsync<Exception>())
            .Which.Message.Should().NotContain("waiting for bed clear confirmation");
        _management.VerifyNoOtherCalls();
        (await _db.DispatchLogs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task MarkReady_WithStaleDispatchState_IsRejectedWithoutDispatch()
    {
        (Printer printer, PrintJob _) = await SeedPendingReadyAsync(remainingGrams: 0);
        AutoDispatchService service = CreateService();
        byte[] reviewedDispatchVersion = printer.DispatchState!.RowVersion!.ToArray();
        printer.DispatchState.QueueRevision++;
        await _db.SaveChangesAsync();

        Func<Task> act = () => service.MarkReadyAsync(printer.Id, reviewedDispatchVersion);

        await act.Should().ThrowAsync<Exception>();
        _management.VerifyNoOtherCalls();
        (await _db.DispatchLogs.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task MarkReady_LegacyOverrideWithStaleFilamentReview_StillDispatchesWithoutOverride()
    {
        // The filament review version is no longer a dispatch precondition for standard jobs.
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 0);
        SetupAcceptedDispatch(job, printer, expectOverride: false);
        AutoDispatchService service = CreateService();
        byte[] reviewedDispatchVersion = printer.DispatchState!.RowVersion!.ToArray();
        SetupSpool(remainingGrams: 40);

        AutoDispatchReadyResult result = await service.MarkReadyAsync(
            printer.Id,
            reviewedDispatchVersion,
            confirmFilamentOverride: true,
            actorSubject: ActorSubject,
            expectedOverrideJobVersion: job.RowVersion,
            expectedFilamentCheckVersion: new byte[32]);

        result.DispatchInitiated.Should().BeTrue();
        result.FilamentCheckChanged.Should().BeFalse();
        result.FilamentOverrideApplied.Should().BeFalse();
        VerifyDispatchedOnce(job);
    }

    [Fact]
    public async Task PendingReadyGate_StillBlocksDispatchOutsideBedClearConfirmation()
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 0);
        DispatchScorer scorer = new(_db, NullLogger<DispatchScorer>.Instance);
        JobDispatchService jobDispatch = CreateJobDispatchService(scorer);

        List<DispatchScore> scores = await scorer.ScorePrintersForJobAsync(job.Id);
        DispatchScore score = scores.Single(candidate => candidate.PrinterId == printer.Id);
        score.Eliminated.Should().BeTrue();
        score.EliminationReasons.Should().Contain(reason =>
            reason.Contains("waiting for bed clear confirmation", StringComparison.Ordinal));

        Func<Task> manual = () => jobDispatch.DispatchJobAsync(job.Id, printer.Id, ActorSubject);
        await manual.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*waiting for bed clear confirmation*");

        // A filament override alone is not authority to bypass the bed-clear gate.
        FilamentOverrideAuthorization filamentOnly = new(
            nameof(FilamentCheckOutcome.Incompatible),
            "Insufficient filament",
            "ASA",
            "ASA",
            0,
            83.5,
            new byte[32],
            printer.RowVersion!.ToArray(),
            OverrideApproved: true);
        Func<Task> overrideOnly = () => jobDispatch.DispatchJobWithFilamentOverrideAsync(
            job.Id,
            printer.Id,
            ActorSubject,
            Convert.ToBase64String(job.RowVersion!),
            printer.DispatchState!.RowVersion!.ToArray(),
            filamentOnly);
        await overrideOnly.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*waiting for bed clear confirmation*");
        _management.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MarkReady_RequestCancellationToken_IsNotPassedToPrinterUpload()
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        SetupAcceptedDispatch(job, printer, expectOverride: false);
        using CancellationTokenSource request = new();

        AutoDispatchReadyResult result = await CreateService().MarkReadyAsync(
            printer.Id,
            printer.DispatchState!.RowVersion!.ToArray(),
            request.Token);

        result.DispatchInitiated.Should().BeTrue();
        _management.Verify(
            service => service.DispatchReviewedJobAsync(
                job.Id.ToString(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization?>(),
                It.Is<CancellationToken>(token => !token.CanBeCanceled)),
            Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkReady_DetachedDispatchStillUploading_HandsOffAsReconciliationPending(
        bool claimCommittedBeforeHandoff)
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        // An unassigned candidate is redacted at review time; the hand-off result reveals it
        // only once the background dispatch has committed its claim for this printer.
        job.AssignedPrinterId = null;
        await _db.SaveChangesAsync();
        TaskCompletionSource<QueuedPrintJobDto> upload =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        Mock<IDetachedReadyDispatchRunner> runner = new(MockBehavior.Strict);
        runner
            .Setup(value => value.StartAsync(
                job.Id,
                printer.Id,
                It.IsAny<string>(),
                Convert.ToBase64String(job.RowVersion!),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization?>()))
            .Callback(() =>
            {
                if (claimCommittedBeforeHandoff)
                {
                    _db.PrintJobs
                        .Where(candidate => candidate.Id == job.Id)
                        .ExecuteUpdate(setters => setters.SetProperty(
                            candidate => candidate.AssignedPrinterId,
                            printer.Id));
                }
            })
            .Returns(upload.Task);
        runner.Setup(value => value.ObserveAfterHandoff(upload.Task, job.Id, printer.Id));
        Mock<IDispatchScorer> candidateScorer = new();
        candidateScorer
            .Setup(scorer => scorer.ScorePrintersForJobAsync(job.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new DispatchScore(
                    printer.Id,
                    printer.Name,
                    TotalScore: 100,
                    ScoreBreakdown: new Dictionary<string, FactorScore>(),
                    Eliminated: false,
                    EliminationReasons: []),
            ]);

        AutoDispatchReadyResult result = await CreateService(
                runner.Object,
                TimeSpan.FromMilliseconds(50),
                candidateScorer.Object)
            .MarkReadyAsync(printer.Id, printer.DispatchState!.RowVersion!.ToArray());

        result.DispatchInitiated.Should().BeTrue();
        result.DispatchReconciliationPending.Should().BeTrue();
        result.DispatchOutcome.Should().BeNull();
        result.NextJob!.Id.Should().Be(job.Id);
        result.NextJob.Name.Should().Be(claimCommittedBeforeHandoff ? job.Name : string.Empty);
        upload.Task.IsCompleted.Should().BeFalse();
        runner.VerifyAll();
        _management.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MarkReady_DetachedDispatchAcceptedWithinWindow_ReturnsAcceptedOutcome()
    {
        (Printer printer, PrintJob job) = await SeedPendingReadyAsync(remainingGrams: 900);
        SetupAcceptedDispatch(job, printer, expectOverride: false);
        JobDispatchService dispatch = CreateJobDispatchService(
            new DispatchScorer(_db, NullLogger<DispatchScorer>.Instance));
        Mock<IDetachedReadyDispatchRunner> runner = new(MockBehavior.Strict);
        runner
            .Setup(value => value.StartAsync(
                It.IsAny<Guid>(),
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization?>()))
            .Returns((Guid jobId, Guid printerId, string user, string etag, byte[] state, FilamentOverrideAuthorization? auth) =>
                dispatch.DispatchBedClearConfirmedJobAsync(jobId, printerId, user, etag, state, auth));

        AutoDispatchReadyResult result = await CreateService(runner.Object, TimeSpan.FromMinutes(5))
            .MarkReadyAsync(printer.Id, printer.DispatchState!.RowVersion!.ToArray());

        result.DispatchInitiated.Should().BeTrue();
        result.DispatchReconciliationPending.Should().BeFalse();
        result.DispatchOutcome.Should().Be(nameof(DispatchAttemptOutcome.Accepted));
        VerifyDispatchedOnce(job);
    }

    private void SetupAcceptedDispatch(PrintJob job, Printer printer, bool expectOverride) =>
        _management
            .Setup(service => service.DispatchReviewedJobAsync(
                job.Id.ToString(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.Is<FilamentOverrideAuthorization?>(authorization =>
                    authorization != null && authorization.OverrideApproved == expectOverride),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueuedPrintJobDto
            {
                Id = job.Id.ToString(),
                AssignedPrinterId = printer.Id.ToString(),
                Status = nameof(PrintJobStatus.Starting),
                DispatchResult = new DispatchAttemptResultDto
                {
                    Outcome = DispatchAttemptOutcome.Accepted,
                },
            });

    private void VerifyDispatchedOnce(PrintJob job) =>
        _management.Verify(
            service => service.DispatchReviewedJobAsync(
                job.Id.ToString(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<FilamentOverrideAuthorization?>(),
                It.IsAny<CancellationToken>()),
            Times.Once);

    private AutoDispatchService CreateService(
        IDetachedReadyDispatchRunner? runner = null,
        TimeSpan? handoffWindow = null,
        IDispatchScorer? candidateScorer = null)
    {
        DispatchScorer scorer = new(_db, NullLogger<DispatchScorer>.Instance);
        _proxy.Setup(value => value.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        Mock<IHubClients> clients = new();
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(_proxy.Object);
        Mock<IHubContext<PrinterHub>> hub = new();
        hub.Setup(value => value.Clients).Returns(clients.Object);
        return new AutoDispatchService(
            _db,
            hub.Object,
            NullLogger<AutoDispatchService>.Instance,
            dispatchScorer: candidateScorer,
            spoolmanService: _spoolman.Object,
            jobDispatchService: CreateJobDispatchService(scorer),
            readyDispatchRunner: runner,
            readyDispatchHandoffWindow: handoffWindow);
    }

    private JobDispatchService CreateJobDispatchService(DispatchScorer scorer)
    {
        Mock<IPartOutputSnapshotService> snapshots = new();
        snapshots
            .Setup(value => value.CaptureJobSnapshotIfAbsentAsync(
                It.IsAny<PrintJob>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        return new JobDispatchService(
            scorer,
            scorer,
            _management.Object,
            _spoolman.Object,
            _db,
            NullLogger<JobDispatchService>.Instance,
            Mock.Of<IFilamentCoverageBroadcaster>(),
            snapshots.Object);
    }

    private void SetupSpool(double remainingGrams) =>
        _spoolman
            .Setup(service => service.GetSpoolByIdAsync(SpoolId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SpoolmanSpoolDto(SpoolId, "ASA spool", "ASA", remainingGrams, null, true));

    private async Task<(Printer Printer, PrintJob Job)> SeedPendingReadyAsync(double remainingGrams)
    {
        SetupSpool(remainingGrams);
        Manufacturer manufacturer = new() { Id = Guid.NewGuid(), Name = "Bed Clear Manufacturer" };
        PrinterModel model = new()
        {
            Id = Guid.NewGuid(),
            Name = "Bed Clear Model",
            ManufacturerId = manufacturer.Id,
        };
        Printer printer = new()
        {
            Id = Guid.NewGuid(),
            Name = "qp4-1",
            ServerUrl = $"http://bed-clear-{Guid.NewGuid():N}.local",
            BackendPort = 7125,
            Backend = (int)PrinterBackend.Moonraker,
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            AutoDispatchEnabled = true,
            IsEnabled = true,
            IsAvailable = true,
            CurrentMaterial = "ASA",
        };
        printer.Toolheads.Add(new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Extruder 1",
            Index = 0,
            IsPrimary = true,
            CurrentSpoolId = SpoolId,
        });
        _db.AddRange(manufacturer, model, printer);
        var camera = new Camera { Id = Guid.NewGuid(), Name = "Bed camera", CameraType = CameraType.Bed };
        _db.AddRange(camera, new CameraPrinter { PrinterId = printer.Id, CameraId = camera.Id, IsPrimary = true });
        await _db.SaveChangesAsync();
        printer.DispatchState = new PrinterDispatchState
        {
            PrinterId = printer.Id,
            AutoDispatchState = AutoDispatchState.PendingReady,
        };
        PrintJob job = new()
        {
            Id = Guid.NewGuid(),
            Name = "queued-asa-job",
            AssignedPrinterId = printer.Id,
            Status = PrintJobStatus.Queued,
            QueuePosition = 1,
            RequiredMaterialType = "ASA",
            EstimatedFilamentUsage = 83.5,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        _db.PrintJobs.Add(job);
        await _db.SaveChangesAsync();
        return (printer, job);
    }
}
