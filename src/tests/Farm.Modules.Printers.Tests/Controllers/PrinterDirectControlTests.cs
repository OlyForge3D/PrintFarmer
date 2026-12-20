using System.Security.Claims;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Modules.Printers.Controllers;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Modules.Printers.Tests.Controllers;

public sealed class PrinterDirectControlTests : IAsyncLifetime, IAsyncDisposable
{
    private readonly string connectionString = $"Data Source=direct_{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Foreign Keys=False";
    private readonly Guid printerId = Guid.NewGuid();
    private readonly Guid userId = Guid.NewGuid();
    private readonly Mock<IQueueResourceAuthorizationService> authorization = new();
    private readonly Mock<IPrintersService> printers = new();
    private readonly ControlCompletionReferences completionReferences = new(new EphemeralDataProtectionProvider());
    private readonly PrintControlVerifier verifier = new(Mock.Of<IServiceScopeFactory>(), NullLogger<PrintControlVerifier>.Instance);
    private SqliteConnection keepAlive = null!;

    /// <summary>The seeded printer as a telemetry worker would report it: same endpoint as the database row.</summary>
    private Printer SeededPrinter => new() { Id = printerId, Name = "Direct motion", Backend = (int)PrinterBackend.Moonraker };

    public async Task InitializeAsync()
    {
        keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync();
        authorization.Setup(service => service.CanAccessPrinterAsync(
            It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        authorization.Setup(service => service.CanActorAccessPrinterAsync(
            It.IsAny<string>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        authorization.Setup(service => service.CanActorAccessPrinterAsync(
            It.IsAny<string>(), printerId, PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        printers.Setup(service => service.FindByIdAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Printer { Id = printerId, Backend = (int)PrinterBackend.Moonraker });
        printers.Setup(service => service.GetMovementStatusAsync(
                It.Is<Printer>(printer => printer.Id == printerId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(printerId, true, "Idle", X: 10, Y: 20, Z: 0));
        await using AppDbContext db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        db.Printers.Add(new Printer { Id = printerId, Name = "Direct motion", Backend = (int)PrinterBackend.Moonraker });
        db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printerId });
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        verifier.Dispose();
        await keepAlive.DisposeAsync();
    }

    async ValueTask IAsyncDisposable.DisposeAsync() => await DisposeAsync();

    [Fact]
    public async Task CancelAsync_PrintingWithUnrelatedBarrier_SendsOnceAndReconcilesWithoutTakingBarrier()
    {
        await using AppDbContext db = CreateContext();
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "Calibration cube",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Printing,
        };
        db.PrintJobs.Add(job);
        (await db.PrinterDispatchStates.SingleAsync()).ActiveJobId = job.Id;
        PrinterActuationLease held = await SeedBarrierAsync(db, "home", DateTime.UtcNow);
        printers.Setup(service => service.ExecuteControlAsync(
            printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());

        ActionResult<CommandResult> result = await CreateController(db).CancelAsync(printerId, default);

        printers.Verify(service => service.ExecuteControlAsync(
            printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(Assert.IsType<CommandResult>(result.Value).Success);
        await using AppDbContext verify = CreateContext();
        Assert.Equal(PrintJobStatus.Cancelled, (await verify.PrintJobs.SingleAsync()).Status);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync();
        Assert.Null(state.ActiveJobId);
        Assert.Null(state.ActiveDispatchAttemptId);
        Assert.Equal(held.CommandId, state.PhysicalControlCommandId);
        Assert.Equal("home", state.PhysicalControlOperation);
        Assert.Equal("Cancelled", (await verify.JobStateHistories.SingleAsync()).ToState);
        Assert.Equal(DispatchBackendCallPhase.Terminal, (await verify.QueueDispatchAttempts.SingleAsync()).BackendCallPhase);
        Assert.Single(await verify.QueueOperationAudits.Where(row =>
            row.Operation == QueueAuditOperations.JobCancel && row.PrintJobId == job.Id).ToListAsync());
        Assert.Single(await verify.QueueDispatchOutbox.Where(row =>
            row.EventType == QueueLifecycleEventWriter.EventTypeJobCancelled).ToListAsync());
        Assert.False(await verify.QueueDispatchOutbox.AnyAsync(row =>
            row.EventType == BackendControlCommandConsumerService.EventType && row.Status == QueueOutboxEventStatus.Pending));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelAsync_UntrackedPrint_ReportsRejectionOrLostResponseWithoutCreatingJob(bool rejected)
    {
        await using AppDbContext db = CreateContext();
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .ReturnsAsync(rejected
                ? BackendControlOutcome.Rejected("unsupported", "internal provider detail")
                : BackendControlOutcome.Unknown("internal provider detail"));

        ActionResult<CommandResult> response = await CreateController(db).CancelAsync(printerId, default);

        ObjectResult result = Assert.IsType<ObjectResult>(response.Result);
        Assert.Equal(rejected ? 502 : 503, result.StatusCode);
        CommandResult command = Assert.IsType<CommandResult>(result.Value);
        Assert.False(command.Success);
        Assert.Contains(rejected ? "Direct motion rejected cancellation" : "Couldn't confirm cancellation on Direct motion", command.Message);
        Assert.Contains("Check the printer", command.Message);
        Assert.DoesNotContain("internal provider detail", command.Message);
        Assert.False(await db.PrintJobs.AnyAsync());
        Assert.False(await db.QueueDispatchOutbox.AnyAsync());
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PauseAsync_CancelFinishesFirst_LateAcceptanceDoesNotRevivePrint()
    {
        await using AppDbContext db = CreateContext();
        var job = new PrintJob { Id = Guid.NewGuid(), Name = "Cube", AssignedPrinterId = printerId, Status = PrintJobStatus.Printing };
        db.PrintJobs.Add(job);
        (await db.PrinterDispatchStates.SingleAsync()).ActiveJobId = job.Id;
        await db.SaveChangesAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.TrySetResult();
                return await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            });
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        Task<ActionResult<CommandResult>> pause = CreateController(db).PauseAsync(printerId, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            ActionResult<CommandResult> cancel = await CreateController(db).CancelAsync(printerId, default)
                .WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(cancel.Value?.Success);
            Assert.False(pause.IsCompleted);
        }
        finally
        {
            release.TrySetResult(BackendControlOutcome.Accepted());
        }

        Assert.True((await pause).Value?.Success);
        Assert.Equal(PrintJobStatus.Cancelled, (await db.PrintJobs.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("Cancelled", (await db.JobStateHistories.SingleAsync()).ToState);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelJobAsync_ReplacementPrint_OnlyUpdatesTargetObservedAtSend(bool replacedBeforeSend)
    {
        await using AppDbContext db = CreateContext();
        var old = new PrintJob { Id = Guid.NewGuid(), Name = "Old", AssignedPrinterId = printerId, Status = PrintJobStatus.Printing };
        var next = new PrintJob { Id = Guid.NewGuid(), Name = "Next", AssignedPrinterId = printerId, Status = PrintJobStatus.Printing };
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.ActiveJobId = old.Id;
        db.PrintJobs.Add(old);
        await db.SaveChangesAsync();
        async Task ReplaceAsync()
        {
            old.Status = PrintJobStatus.Completed;
            state.ActiveJobId = next.Id;
            db.PrintJobs.Add(next);
            await db.SaveChangesAsync();
        }

        if (replacedBeforeSend)
        {
            await ReplaceAsync();
        }

        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (!replacedBeforeSend)
                {
                    await ReplaceAsync();
                }

                return BackendControlOutcome.Accepted();
            });
        OperatorControlResult? result = await CreateControls().TryExecuteJobAsync(
            CreateController(db).User, old.Id, BackendControlOperation.Cancel, Farm.Infrastructure.Security.PrintFarmerPermissions.Queue.Cancel, default);

        Assert.True(result?.Accepted);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()), Times.Once);
        await using AppDbContext verify = CreateContext();
        Assert.Equal(PrintJobStatus.Completed, (await verify.PrintJobs.SingleAsync(j => j.Id == old.Id)).Status);
        Assert.Equal(replacedBeforeSend ? PrintJobStatus.Cancelled : PrintJobStatus.Printing,
            (await verify.PrintJobs.SingleAsync(j => j.Id == next.Id)).Status);
        Assert.Equal(replacedBeforeSend ? null : next.Id, (await verify.PrinterDispatchStates.SingleAsync()).ActiveJobId);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("false")]
    [InlineData("exception")]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task EmergencyStopAsync_HeldManualCommand_PreservesFenceForEveryOutcome(string outcome)
    {
        await using AppDbContext manualDb = CreateContext();
        PrinterActuationResult manual = await CreateActuation(manualDb)
            .AcquireDirectAsync(printerId, userId.ToString(), "home");
        Assert.True(manual.Success);
        string before = await ReadDispatchSnapshotAsync();
        Guid[] originalEvents = await manualDb.QueueDispatchOutbox.Select(row => row.Id).ToArrayAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var clock = new DirectControlTestClock();
        using var caller = new CancellationTokenSource();
        CancellationToken sendToken = default;
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken token) =>
            {
                sendToken = token;
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
                if (outcome == "exception")
                {
                    throw new IOException("Stop response lost");
                }

                return outcome == "success";
            });
        await using AppDbContext stopDb = CreateContext();
        Task<ActionResult<CommandResult>> pending = CreateController(stopDb, clock)
            .EmergencyStopAsync(printerId, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            Assert.Equal(before, await ReadDispatchSnapshotAsync());
            if (outcome == "cancel")
            {
                caller.Cancel();
            }
            else if (outcome == "timeout")
            {
                clock.Advance(TimeSpan.FromSeconds(19));
                Assert.False(sendToken.IsCancellationRequested);
                Assert.False(pending.IsCompleted);
                clock.Advance(TimeSpan.FromSeconds(1));
            }
            else
            {
                release.TrySetResult();
            }

            if (outcome == "cancel")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => pending.WaitAsync(TimeSpan.FromSeconds(10)));
            }
            else
            {
                ActionResult<CommandResult> response = await pending.WaitAsync(TimeSpan.FromSeconds(10));
                if (outcome == "success")
                {
                    CommandResult result = Assert.IsType<CommandResult>(response.Value);
                    Assert.True(result.Success);
                    Assert.Contains("accepted", result.Message, StringComparison.OrdinalIgnoreCase);
                    Assert.Contains("not confirmed", result.Message, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    ObjectResult error = Assert.IsType<ObjectResult>(response.Result);
                    Assert.Equal(503, error.StatusCode);
                    CommandResult result = Assert.IsType<CommandResult>(error.Value);
                    Assert.False(result.Success);
                    Assert.Contains("Couldn't confirm emergency stop on Direct motion", result.Message);
                }
            }

            if (outcome is "cancel" or "timeout")
            {
                Assert.True(sendToken.IsCancellationRequested);
                Assert.False(release.Task.IsCompleted);
            }

            Assert.Equal(before, await ReadDispatchSnapshotAsync());
            await using AppDbContext verify = CreateContext();
            Assert.Equal(originalEvents, await verify.QueueDispatchOutbox.Select(row => row.Id).ToArrayAsync());
            Assert.False(await verify.QueueDispatchAttempts.AnyAsync());
            printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
            authorization.Verify(service => service.CanAccessPrinterAsync(
                It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()), Times.Once);
            authorization.Verify(service => service.CanActorAccessPrinterAsync(
                userId.ToString(), printerId, PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>()), Times.Never);
            authorization.Verify(service => service.CanActorAccessPrinterAsync(
                userId.ToString(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Theory]
    [InlineData("emergency-stop")]
    [InlineData("stop")]
    public async Task EmergencyStopAsync_ManualFinishesAndPrintTakesOwnership_StillStopsSelectedPrinter(string route)
    {
        await using AppDbContext manualDb = CreateContext();
        PrinterPhysicalActuationService manualService = CreateActuation(manualDb);
        PrinterActuationResult manual = await manualService.AcquireDirectAsync(printerId, userId.ToString(), "move");
        Assert.NotNull(manual.Lease);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.TrySetResult();
                await resume.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return true;
            });
        await using AppDbContext stopDb = CreateContext();
        PrintersController controller = CreateController(stopDb);
        Task<ActionResult<CommandResult>> pending = route == "stop"
            ? controller.StopAsync(printerId, default)
            : controller.EmergencyStopAsync(printerId, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string successor;
        try
        {
            await manualService.CompleteDirectAsync(manual.Lease, true);
            await using AppDbContext nextDb = CreateContext();
            PrinterDispatchState state = await nextDb.PrinterDispatchStates.SingleAsync();
            state.ActiveJobId = Guid.NewGuid();
            state.ActiveDispatchAttemptId = Guid.NewGuid();
            await SeedBarrierAsync(nextDb, "start", DateTime.UtcNow, state.ActiveDispatchAttemptId);
            nextDb.PrintJobs.Add(new PrintJob
            {
                Id = state.ActiveJobId.Value,
                Name = "New owner",
                AssignedPrinterId = printerId,
                Status = PrintJobStatus.Printing,
            });
            await nextDb.SaveChangesAsync();
            successor = await ReadDispatchSnapshotAsync();
        }
        finally
        {
            resume.TrySetResult();
        }

        ActionResult<CommandResult> response = await pending.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
        Assert.Equal(successor, await ReadDispatchSnapshotAsync());
        await using AppDbContext verify = CreateContext();
        Assert.False(await verify.QueueDispatchOutbox.AnyAsync(row =>
            row.EventType == BackendControlCommandConsumerService.EventType));
        printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EmergencyStopAsync_SendBlocked_DoesNotHoldDatabaseWriterLock()
    {
        await using AppDbContext seed = CreateContext();
        await SeedBarrierAsync(seed, "home", DateTime.UtcNow);
        Guid otherId = Guid.NewGuid();
        seed.Printers.Add(new Printer { Id = otherId, Name = "Other printer", ServerUrl = "http://other-printer.invalid" });
        await seed.SaveChangesAsync();
        string before = await ReadDispatchSnapshotAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return true;
            });
        await using AppDbContext stopDb = CreateContext();
        Task<ActionResult<CommandResult>> pending = CreateController(stopDb).EmergencyStopAsync(printerId, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await using AppDbContext writer = CreateContext();
            Printer other = await writer.Printers.SingleAsync(row => row.Id == otherId);
            other.Name = "Updated while stop is in flight";
            await writer.SaveChangesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await using AppDbContext reader = CreateContext();
            Assert.Equal(other.Name, (await reader.Printers.SingleAsync(row => row.Id == otherId)).Name);
            Assert.False(pending.IsCompleted);
            Assert.Equal(before, await ReadDispatchSnapshotAsync());
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.True(Assert.IsType<CommandResult>((await pending.WaitAsync(TimeSpan.FromSeconds(10))).Value).Success);
        Assert.Equal(before, await ReadDispatchSnapshotAsync());
        printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PauseAsync_Accepted_IsPendingUntilTheServerObservesThePrinterPaused()
    {
        await using AppDbContext db = CreateContext();
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted("cmd-1", completionPending: true));
        PrintersController controller = CreateCompletionController(db);
        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Printing);

        ActionResult<CommandResult> response = await controller.PauseAsync(printerId, default);

        CommandResult accepted = Assert.IsType<CommandResult>(response.Value);
        Assert.True(accepted.Success);
        ControlCompletionHandle handle = Assert.IsType<ControlCompletionHandle>(accepted.Completion);
        Assert.Equal(printerId, handle.PrinterId);
        Assert.NotNull(handle.Id);
        Assert.DoesNotContain("cmd-1", handle.Ref);

        ControlCompletionDto pending = Assert.IsType<ControlCompletionDto>(
            (await controller.GetControlCompletionAsync(printerId, handle.Ref, default)).Value);
        Assert.Equal(("pending", "pause", handle.Id), (pending.Status, pending.Operation, pending.Id));

        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Paused);

        ControlCompletionDto completed = Assert.IsType<ControlCompletionDto>(
            (await controller.GetControlCompletionAsync(printerId, handle.Ref, default)).Value);
        Assert.Equal(("completed", PrintControlVerificationReasons.PrinterStateObserved), (completed.Status, completed.Reason));

        // Reading the verdict contacts no printer and never resends the command.
        printers.Verify(p => p.ReadControlCompletionAsync(
            It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task PauseAsync_StateReachedBeforeTheSendStarts_IsNotEvidence_StateReachedDuringItIs()
    {
        await using AppDbContext db = CreateContext();
        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Printing);

        // Pre-send: the printer reports paused while access is still being checked.
        authorization.Setup(service => service.CanAccessPrinterAsync(
            It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .Callback(() => verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Paused))
            .ReturnsAsync(true);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted("already-paused", completionPending: false));
        PrintersController controller = CreateCompletionController(db);

        CommandResult early = Assert.IsType<CommandResult>((await controller.PauseAsync(printerId, default)).Value);
        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Paused);
        Assert.Equal("pending", (await controller.GetControlCompletionAsync(printerId, early.Completion!.Ref, default)).Value!.Status);

        // During the send: the printer leaves paused and pauses again, a real transition.
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Printing);
                verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Paused);
            })
            .ReturnsAsync(BackendControlOutcome.Accepted("transition", completionPending: false));

        CommandResult during = Assert.IsType<CommandResult>((await controller.PauseAsync(printerId, default)).Value);
        Assert.Equal("completed", (await controller.GetControlCompletionAsync(printerId, during.Completion!.Ref, default)).Value!.Status);
    }

    [Fact]
    public async Task PauseAsync_UsesTheBaselineTheServiceCapturedAtTheProviderCall()
    {
        await using AppDbContext db = CreateContext();
        string endpoint = PrintControlVerifier.EndpointFingerprint(SeededPrinter);
        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Printing);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                // Paused during the service's own lookup, before its provider-call boundary.
                verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Paused);
                return BackendControlOutcome.Accepted("late-boundary", completionPending: false) with
                {
                    EvidenceBaseline = verifier.CaptureBaseline(printerId, endpoint),
                };
            });

        CommandResult result = Assert.IsType<CommandResult>((await CreateCompletionController(db).PauseAsync(printerId, default)).Value);

        Assert.Equal(PrintControlVerificationStatus.Pending, verifier.Find(printerId, "late-boundary", endpoint)?.Status);
        Assert.NotNull(result.Completion);
    }

    [Fact]
    public async Task PauseAsync_SentToAnotherEndpointThanTheSnapshot_OffersNoCompletionRead()
    {
        await using AppDbContext db = CreateContext();
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted("repointed", completionPending: false) with
            {
                EvidenceBaseline = verifier.CaptureBaseline(printerId, "another-endpoint"),
            });

        CommandResult result = Assert.IsType<CommandResult>((await CreateCompletionController(db).PauseAsync(printerId, default)).Value);

        Assert.True(result.Success);
        Assert.Null(result.Completion);
        Assert.Null(verifier.Find(printerId, "repointed", "another-endpoint"));
    }

    [Fact]
    public async Task GetControlCompletionAsync_ValidReferenceTheServerNoLongerHolds_IsUnknownNotFailed()
    {
        await using AppDbContext db = CreateContext();
        string reference = completionReferences.Protect(printerId, "endpoint", "cmd-before-restart");

        ActionResult<ControlCompletionDto> read =
            await CreateCompletionController(db).GetControlCompletionAsync(printerId, reference, default);

        ControlCompletionDto dto = Assert.IsType<ControlCompletionDto>(read.Value);
        Assert.Equal(("unknown", PrintControlVerificationReasons.NotTracked), (dto.Status, dto.Reason));
    }

    [Fact]
    public async Task CancelAsync_UnknownDeliveryWithRecordedCommand_StillOffersCompletionRead()
    {
        await using AppDbContext db = CreateContext();
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("refused and still in progress") with { ProviderCommandId = "cmd-9" });

        ActionResult<CommandResult> response = await CreateCompletionController(db).CancelAsync(printerId, default);

        ObjectResult result = Assert.IsType<ObjectResult>(response.Result);
        Assert.Equal(503, result.StatusCode);
        CommandResult unknown = Assert.IsType<CommandResult>(result.Value);
        Assert.False(unknown.Success);
        Assert.NotNull(unknown.Completion);
        Assert.True(completionReferences.TryUnprotect(unknown.Completion!.Ref, printerId, out ControlCompletionTarget? target));
        Assert.Equal("cmd-9", target.ProviderCommandId);
        Assert.Equal(
            PrintControlVerificationStatus.Pending,
            verifier.Find(printerId, "cmd-9", target.EndpointFingerprint)?.Status);
    }

    [Fact]
    public async Task ResumeAsync_Rejected_OffersNoCompletionRead()
    {
        await using AppDbContext db = CreateContext();
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Resume, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Rejected("refused", "not printing") with { ProviderCommandId = "cmd-7" });

        ActionResult<CommandResult> response = await CreateCompletionController(db).ResumeAsync(printerId, default);

        Assert.Null(Assert.IsType<CommandResult>(Assert.IsType<ObjectResult>(response.Result).Value).Completion);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("foreign")]
    [InlineData("hidden")]
    public async Task GetControlCompletionAsync_RawForeignOrHiddenReference_IsNotFoundWithoutPrinterRead(string scenario)
    {
        await using AppDbContext db = CreateContext();
        string reference = scenario switch
        {
            "raw" => "cmd-1",
            "foreign" => completionReferences.Protect(Guid.NewGuid(), "endpoint", "cmd-1"),
            _ => completionReferences.Protect(printerId, "endpoint", "cmd-1"),
        };

        if (scenario == "hidden")
        {
            authorization.Setup(service => service.CanAccessPrinterAsync(
                It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
                .ReturnsAsync(false);
        }

        ActionResult<ControlCompletionDto> read =
            await CreateCompletionController(db).GetControlCompletionAsync(printerId, reference, default);

        Assert.IsType<NotFoundResult>(read.Result);
        printers.Verify(
            p => p.ReadControlCompletionAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task GetControlCompletionAsync_DesktopExchangeToken_ReadsWithSameAccessAsTheControl()
    {
        await using AppDbContext db = CreateContext();
        var exchange = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(Farm.Infrastructure.Authorization.DesktopScopeClaims.TokenUse,
                    Farm.Infrastructure.Authorization.DesktopScopeClaims.DesktopExchangeTokenUse),
            ], "test"));
        authorization.Setup(service => service.CanAccessPrinterAsync(
            It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted("cmd-1", completionPending: false));
        PrintersController controller = CreateCompletionController(db, exchange);

        CommandResult accepted = Assert.IsType<CommandResult>((await controller.PauseAsync(printerId, default)).Value);
        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Printing);
        verifier.ObservePrinterActivity(SeededPrinter, ObservedPrintActivity.Paused);
        ActionResult<ControlCompletionDto> read = await controller.GetControlCompletionAsync(printerId, accepted.Completion!.Ref, default);

        Assert.Equal("completed", Assert.IsType<ControlCompletionDto>(read.Value).Status);
    }

    [Fact]
    public async Task ControlResponses_SerializeCompletionCamelCase_AndOmitItWithoutHandle()
    {
        await using AppDbContext db = CreateContext();
        var apiJson = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        };
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted("cmd-1", completionPending: true));
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Resume, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        PrintersController controller = CreateCompletionController(db);

        JsonElement withHandle = JsonSerializer.SerializeToElement((await controller.PauseAsync(printerId, default)).Value, apiJson);
        JsonElement withoutId = JsonSerializer.SerializeToElement((await controller.ResumeAsync(printerId, default)).Value, apiJson);

        JsonElement completion = withHandle.GetProperty("completion");
        Assert.Equal(printerId, completion.GetProperty("printerId").GetGuid());
        Assert.False(string.IsNullOrWhiteSpace(completion.GetProperty("ref").GetString()));
        Assert.True(withoutId.GetProperty("success").GetBoolean());
        Assert.False(withoutId.TryGetProperty("completion", out _));
    }

    [Fact]
    public async Task EmergencyStopAsync_HiddenPrinter_DoesNotSend()
    {
        await using AppDbContext db = CreateContext();
        await SeedBarrierAsync(db, "home", DateTime.UtcNow);
        string before = await ReadDispatchSnapshotAsync();
        authorization.Setup(service => service.CanAccessPrinterAsync(
            It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        ActionResult<CommandResult> response = await CreateController(db).EmergencyStopAsync(printerId, default);

        Assert.IsType<NotFoundObjectResult>(response.Result);
        Assert.Equal(before, await ReadDispatchSnapshotAsync());
        Assert.False(await db.QueueDispatchOutbox.AnyAsync());
        printers.Verify(service => service.EmergencyStopAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EmergencyStopAsync_FileOperationInProgress_StopsOnceWithoutTouchingCurrentFence()
    {
        await using AppDbContext db = CreateContext();
        await SeedBarrierAsync(db, "printer_file_delete", DateTime.UtcNow);
        string before = await ReadDispatchSnapshotAsync();
        var actuation = new Mock<IPrinterPhysicalActuationService>(MockBehavior.Strict);
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        ActionResult<CommandResult> response = await CreateController(db, actuation: actuation.Object)
            .EmergencyStopAsync(printerId, default);

        Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
        Assert.Equal(before, await ReadDispatchSnapshotAsync());
        actuation.VerifyNoOtherCalls();
        printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("emergency-stop")]
    [InlineData("stop")]
    public async Task EmergencyStopAsync_ActivePrint_SendsDirectlyAndRecordsTerminalAttempt(string route)
    {
        await using AppDbContext db = CreateContext();
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "Existing print",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Printing,
        };
        db.PrintJobs.Add(job);
        (await db.PrinterDispatchStates.SingleAsync()).ActiveJobId = job.Id;
        await db.SaveChangesAsync();
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        PrintersController controller = CreateController(db);

        ActionResult<CommandResult> response = route == "stop"
            ? await controller.StopAsync(printerId, default)
            : await controller.EmergencyStopAsync(printerId, default);

        Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
        QueueDispatchOutbox command = Assert.Single(await db.QueueDispatchOutbox.ToListAsync(),
            row => row.EventType == BackendControlCommandConsumerService.ObservationEventType);
        QueueDispatchAttempt attempt = Assert.Single(await db.QueueDispatchAttempts.ToListAsync());
        Assert.Equal(job.Id, attempt.PrintJobId);
        Assert.Equal(attempt.Id, command.AttemptId);
        using JsonDocument payload = JsonDocument.Parse(command.PayloadJson);
        Assert.Equal("emergencystop", payload.RootElement.GetProperty("operation").GetString());
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        Assert.Null(state.PhysicalControlCommandId);
        Assert.Null(state.ActiveDispatchAttemptId);
        Assert.Equal(QueueOutboxEventStatus.Published, command.Status);
        Assert.Equal(DispatchBackendCallPhase.Terminal, attempt.BackendCallPhase);
        printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EmergencyStopAsync_IdlePrinter_ExecutesDirectBackendControl()
    {
        await using AppDbContext db = CreateContext();
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        ActionResult<CommandResult> result = await CreateController(db).EmergencyStopAsync(printerId, default);
        Assert.True(result.Value?.Success);
        printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
        Assert.False(await db.PrintJobs.AnyAsync());
    }

    [Fact]
    public async Task EmergencyStopAsync_IdlePrinter_TimesOutAtTwentySecondsWithoutCreatingFence()
    {
        var clock = new DirectControlTestClock();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken sendToken = default;
        printers.Setup(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken token) =>
            {
                sendToken = token;
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
                return true;
            });
        await using AppDbContext db = CreateContext();
        Task<ActionResult<CommandResult>> pending = CreateController(db, clock).EmergencyStopAsync(printerId, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            clock.Advance(TimeSpan.FromSeconds(19));
            Assert.False(sendToken.IsCancellationRequested);
            Assert.False(pending.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(1));
            ActionResult<CommandResult> response = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(503, Assert.IsType<ObjectResult>(response.Result).StatusCode);
            Assert.True(sendToken.IsCancellationRequested);
            Assert.False(release.Task.IsCompleted);
            await using AppDbContext verify = CreateContext();
            PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync();
            Assert.Null(state.PhysicalControlCommandId);
            Assert.False(state.PhysicalControlRequiresReconciliation);
            Assert.Equal(QueueAuditOutcomes.Unknown, (await verify.QueueOperationAudits.SingleAsync()).Outcome);
            Assert.False(await verify.QueueDispatchOutbox.AnyAsync(row =>
                row.EventType == PrinterPhysicalActuationService.EventTypeCompleted));
            printers.Verify(service => service.EmergencyStopAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    private async Task<string> ReadDispatchSnapshotAsync()
    {
        await using AppDbContext db = CreateContext();
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync(row => row.PrinterId == printerId);
        return JsonSerializer.Serialize(db.Entry(state).Properties.ToDictionary(
            property => property.Metadata.Name, property => property.CurrentValue));
    }

    [Fact]
    public async Task HomeAsync_UnsupportedEndpoint_CompletesRejectedWithoutUnknownOutcomeOrReplay()
    {
        const string message = "This PrusaLink firmware does not expose remote Home or jog controls. Use the printer's physical controls.";
        printers.Setup(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PrinterBackendUnsupportedException(message));
        await using AppDbContext db = CreateContext();

        ActionResult<CommandResult> result = await CreateController(db).HomeAsync(printerId, default);

        ObjectResult response = Assert.IsType<ObjectResult>(result.Result);
        Assert.Equal(502, response.StatusCode);
        CommandResult command = Assert.IsType<CommandResult>(response.Value);
        Assert.False(command.Success);
        Assert.Equal(message, command.Message);
        Assert.False(await db.QueueDispatchOutbox.AnyAsync(row => row.EventType == PrinterPhysicalActuationService.EventTypeUnknown));
        Assert.False(await db.QueueDispatchOutbox.AnyAsync(row => row.EventType == PrinterPhysicalActuationService.EventTypeCompleted));
        Assert.Single(await db.QueueDispatchOutbox.Where(row => row.EventType == PrinterPhysicalActuationService.EventTypeFailed).ToListAsync());
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        Assert.Null(state.PhysicalControlCommandId);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        printers.Verify(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("false")]
    [InlineData("exception")]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task HomeAsync_BackendOutcome_ReleasesBarrierOnlyAfterIoWithoutReplay(string outcome)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = new CancellationTokenSource();
        var clock = new DirectControlTestClock();
        printers.Setup(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>()))
            .Returns(async (Guid _, CancellationToken token) =>
            {
                using CancellationTokenRegistration registration = token.Register(() => cancellationObserved.TrySetResult());
                entered.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(30));
                token.ThrowIfCancellationRequested();
                if (outcome == "exception")
                {
                    throw new IOException("Response lost");
                }

                return outcome == "success";
            });
        await using AppDbContext commandDb = CreateContext();
        PrintersController controller = CreateController(commandDb, clock);
        Task<ActionResult<CommandResult>> pending = controller.HomeAsync(printerId, caller.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await AssertBarrierBlocksCompetitorAsync();
            if (outcome == "cancel")
            {
                caller.Cancel();
            }
            else if (outcome == "timeout")
            {
                clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
                Assert.False(pending.IsCompleted);
                Assert.False(cancellationObserved.Task.IsCompleted);
                clock.Advance(TimeSpan.FromSeconds(1));
            }

            if (outcome is "cancel" or "timeout")
            {
                await cancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(pending.IsCompleted);
                await AssertBarrierBlocksCompetitorAsync();
            }
        }
        finally
        {
            release.TrySetResult();
        }

        if (outcome == "cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        else
        {
            ActionResult<CommandResult> response = await pending.WaitAsync(TimeSpan.FromSeconds(10));
            if (outcome == "success")
            {
                Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
            }
            else
            {
                ObjectResult error = Assert.IsType<ObjectResult>(response.Result);
                Assert.Equal(503, error.StatusCode);
                Assert.False(Assert.IsType<CommandResult>(error.Value).Success);
            }
        }

        await using AppDbContext verify = CreateContext();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync();
        Assert.Null(state.PhysicalControlCommandId);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        string eventType = outcome == "success"
            ? PrinterPhysicalActuationService.EventTypeCompleted
            : PrinterPhysicalActuationService.EventTypeUnknown;
        Assert.Single(await verify.QueueDispatchOutbox.Where(row => row.EventType == eventType).ToListAsync());
        if (outcome != "success")
        {
            Assert.False(await verify.QueueDispatchOutbox.AnyAsync(row => row.EventType == PrinterPhysicalActuationService.EventTypeCompleted));
        }

        PrinterActuationResult next = await CreateActuation(verify).AcquireDirectAsync(printerId, userId.ToString(), "move");
        Assert.True(next.Success);
        Assert.NotNull(next.Lease);
        await CreateActuation(verify).CompleteDirectAsync(next.Lease, false);
        printers.Verify(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("home_xy")]
    [InlineData("home_z")]
    [InlineData("move")]
    [InlineData("move_to")]
    [InlineData("set_temperature")]
    [InlineData("set_fan_speed")]
    [InlineData("set_sensor_value")]
    [InlineData("turn_off_heaters")]
    [InlineData("adjust_z_offset")]
    [InlineData("set_speed_factor")]
    [InlineData("set_flow_factor")]
    [InlineData("extrude_filament")]
    [InlineData("filament_load")]
    [InlineData("filament_unload")]
    [InlineData("filament_change")]
    [InlineData("mmu_unload")]
    [InlineData("disable_motors")]
    public async Task MarkDirectUnknownAsync_ManualCommand_ReleasesBarrierAndPreservesUnknown(string operation)
    {
        await using AppDbContext db = CreateContext();
        PrinterPhysicalActuationService service = CreateActuation(db);
        PrinterActuationResult acquired = await service.AcquireDirectAsync(printerId, userId.ToString(), operation);
        Assert.NotNull(acquired.Lease);
        await service.MarkDirectUnknownAsync(acquired.Lease, "backend_unreachable");
        Assert.Null((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
        Assert.Single(await db.QueueDispatchOutbox.Where(row => row.EventType == PrinterPhysicalActuationService.EventTypeUnknown).ToListAsync());
        Assert.False(await db.QueueDispatchOutbox.AnyAsync(row => row.EventType == PrinterPhysicalActuationService.EventTypeCompleted));
    }

    [Fact]
    public async Task MarkDirectUnknownAsync_ActiveJobAppeared_PreservesFenceAndOwnership()
    {
        await using AppDbContext db = CreateContext();
        PrinterPhysicalActuationService service = CreateActuation(db);
        PrinterActuationResult acquired = await service.AcquireDirectAsync(printerId, userId.ToString(), "set_temperature");
        Assert.NotNull(acquired.Lease);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        Guid activeJobId = Guid.NewGuid();
        state.ActiveJobId = activeJobId;
        await db.SaveChangesAsync();

        await service.MarkDirectUnknownAsync(acquired.Lease, "response_lost");

        Assert.Equal(acquired.Lease.CommandId, state.PhysicalControlCommandId);
        Assert.Equal(activeJobId, state.ActiveJobId);
        Assert.True(state.PhysicalControlRequiresReconciliation);
        Assert.Single(await db.QueueDispatchOutbox.Where(row => row.EventType == PrinterPhysicalActuationService.EventTypeUnknown).ToListAsync());
    }

    [Theory]
    [InlineData("exclude_object")]
    [InlineData("set_flow_factor")]
    public async Task AcquireActiveAsync_ViewOnly_LeasesLiveControlForActiveJob(string operation)
    {
        authorization.Setup(service => service.CanActorAccessPrinterAsync(
            It.IsAny<string>(), printerId, PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await using AppDbContext db = CreateContext();
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "Active print",
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Printing,
        };
        db.PrintJobs.Add(job);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.ActiveJobId = job.Id;
        await db.SaveChangesAsync();

        PrinterActuationResult result = await CreateActuation(db).AcquireActiveAsync(printerId, userId.ToString(), operation);

        Assert.True(result.Success);
        Assert.NotNull(result.Lease?.AttemptId);
        Assert.Equal(result.Lease.CommandId, state.PhysicalControlCommandId);
        Assert.Equal(job.Id, state.ActiveJobId);
    }

    [Theory]
    [InlineData("save_z_offset")]
    [InlineData("set_active_spool")]
    [InlineData("gcode_upload")]
    [InlineData("mmu_unknown")]
    public async Task AcquireDirectAsync_ViewOnly_DoesNotAuthorizeOtherWrites(string operation)
    {
        authorization.Setup(service => service.CanActorAccessPrinterAsync(
            It.IsAny<string>(), printerId, PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await using AppDbContext db = CreateContext();

        PrinterActuationResult result = await CreateActuation(db).AcquireDirectAsync(printerId, userId.ToString(), operation);

        Assert.Equal(PrinterActuationResultCode.PrinterNotFound, result.Code);
        Assert.Null((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
    }

    [Fact]
    public async Task HomeAsync_AuthorizationDenied_ProducesNoBackendIoOrBarrier()
    {
        authorization.Setup(service => service.CanActorAccessPrinterAsync(
            It.IsAny<string>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        await using AppDbContext db = CreateContext();
        ActionResult<CommandResult> response = await CreateController(db).HomeAsync(printerId, default);
        Assert.Equal(404, Assert.IsAssignableFrom<ObjectResult>(response.Result).StatusCode);
        printers.Verify(service => service.SendHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
    }

    [Theory]
    [InlineData(double.NaN, null)]
    [InlineData(double.PositiveInfinity, null)]
    [InlineData(double.NegativeInfinity, null)]
    [InlineData(1d, 0d)]
    [InlineData(1d, -1d)]
    [InlineData(1d, double.NaN)]
    [InlineData(1d, double.PositiveInfinity)]
    [InlineData(null, null)]
    public async Task ManualMoveAsync_InvalidInput_RejectsBothRoutesBeforeAcquiring(double? x, double? feedrate)
    {
        var backend = new Mock<IPrintersService>(MockBehavior.Strict);
        var actuation = new Mock<IPrinterPhysicalActuationService>(MockBehavior.Strict);
        PrintersController controller = PrintersControllerControlGuardsTests.CreateController(
            backend, new Mock<IPrinterStatusCacheReader>(), out _, realActuation: actuation.Object);
        var request = new MoveRequest(x, null, null, feedrate);

        Assert.IsType<BadRequestObjectResult>((await controller.MoveAsync(printerId, request, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.MoveToAsync(printerId, request, default)).Result);

        backend.VerifyNoOtherCalls();
        actuation.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualMoveAsync_Moonraker_DispatchesWithoutGeometryOrPositionPreflight(bool absolute)
    {
        var observed = new PrinterStatusDto(printerId, true, "Idle", X: 10, Y: 20, Z: 0);
        printers.Setup(service => service.GetMovementStatusAsync(
            It.Is<Printer>(printer => printer.Id == printerId), It.IsAny<CancellationToken>())).ReturnsAsync(observed);
        printers.Setup(service => service.MoveAsync(printerId, 2, null, 0.2, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PrinterControlOutcome.Ok);
        printers.Setup(service => service.MoveToAsync(printerId, 2, null, 0.2, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PrinterControlOutcome.Ok);
        var safety = new Mock<IPrinterSafetyGuard>(MockBehavior.Strict);
        await using AppDbContext db = CreateContext();
        PrintersController controller = PrintersControllerControlGuardsTests.CreateController(
            printers, new Mock<IPrinterStatusCacheReader>(MockBehavior.Strict), out _,
            safetyGuard: safety, realActuation: CreateActuation(db));
        var request = new MoveRequest(2, null, 0.2, null);

        ActionResult<CommandResult> response = absolute
            ? await controller.MoveToAsync(printerId, request, default)
            : await controller.MoveAsync(printerId, request, default);

        Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
        printers.Verify(service => service.GetMovementStatusAsync(
            It.Is<Printer>(printer => printer.Id == printerId), It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(service => service.GetStatusDtoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(service => service.MoveAsync(printerId, 2, null, 0.2, null, It.IsAny<CancellationToken>()),
            absolute ? Times.Never() : Times.Once());
        printers.Verify(service => service.MoveToAsync(printerId, 2, null, 0.2, null, It.IsAny<CancellationToken>()),
            absolute ? Times.Once() : Times.Never());
        safety.VerifyNoOtherCalls();
        Assert.Null((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("move")]
    public async Task ManualControlAsync_SnapshotUnavailable_StillSendsOneNativeCommand(string route)
    {
        printers.Setup(service => service.GetMovementStatusAsync(
                It.Is<Printer>(printer => printer.Id == printerId), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new IOException("Snapshot unavailable"));
        printers.Setup(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        printers.Setup(service => service.MoveAsync(printerId, 1, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PrinterControlOutcome.Ok);
        await using AppDbContext db = CreateContext();
        PrintersController controller = CreateController(db);
        ActionResult<CommandResult> response = route == "home"
            ? await controller.HomeAsync(printerId, default)
            : await controller.MoveAsync(printerId, new MoveRequest(1, null, null, null), default);

        Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        Assert.Null(state.PhysicalControlCommandId);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        Assert.Single(printers.Invocations, invocation => invocation.Method.Name is "SendHomeAsync" or "MoveAsync");
        printers.Verify(service => service.GetMovementStatusAsync(
            It.IsAny<Printer>(), It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(service => service.GetStatusDtoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("Printing", true)]
    [InlineData("Idle", false)]
    [InlineData("unknown", true)]
    public async Task HomeAsync_StaleStatusDoesNotProveReadiness_LetsNativeBackendDecide(string state, bool online)
    {
        printers.Setup(service => service.GetMovementStatusAsync(
                It.Is<Printer>(printer => printer.Id == printerId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(printerId, online, state));
        printers.Setup(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using AppDbContext db = CreateContext();
        ActionResult<CommandResult> response = await CreateController(db).HomeAsync(printerId, default);
        Assert.True(Assert.IsType<CommandResult>(response.Value).Success);
        Assert.Null((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
        printers.Verify(service => service.SendHomeAsync(printerId, It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(service => service.GetMovementStatusAsync(It.IsAny<Printer>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("printer_not_homed")]
    [InlineData("printer_travel_limit")]
    public async Task MoveToAsync_ApplicationSafetyRejected_LetsNativeBackendDecide(string code)
    {
        var safety = new Mock<IPrinterSafetyGuard>();
        safety.Setup(service => service.ValidateObservedManualMoveAsync(
            printerId, It.IsAny<PrinterSafetyMoveRequest>(),
            It.IsAny<PrinterStatusDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PrinterSafetyValidationResult.Reject(409, code, "Unsafe move."));
        printers.Setup(service => service.MoveToAsync(
                printerId, 1, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PrinterControlOutcome.BackendBusy);
        await using AppDbContext db = CreateContext();
        PrintersController controller = PrintersControllerControlGuardsTests.CreateController(
            printers, new Mock<IPrinterStatusCacheReader>(), out _, safetyGuard: safety, realActuation: CreateActuation(db));
        ActionResult<CommandResult> response = await controller.MoveToAsync(
            printerId, new MoveRequest(1, null, null, null), default);
        ObjectResult error = Assert.IsAssignableFrom<ObjectResult>(response.Result);
        Assert.Equal(409, error.StatusCode);
        Assert.False(Assert.IsType<CommandResult>(error.Value).Success);
        safety.VerifyNoOtherCalls();
        Assert.Null((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
        printers.Verify(service => service.MoveToAsync(
            It.IsAny<Guid>(), It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<double?>(),
            It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AcquireDirectAsync_ActiveDispatch_RejectsWithoutBackendIo()
    {
        await using AppDbContext db = CreateContext();
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.ActiveDispatchAttemptId = Guid.NewGuid();
        await db.SaveChangesAsync();
        ActionResult<CommandResult> response = await CreateController(db).HomeAsync(printerId, default);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(response.Result).StatusCode);
        printers.Verify(service => service.SendHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Null(state.PhysicalControlCommandId);
    }

    [Theory]
    [InlineData("home")]
    [InlineData("home_xy")]
    [InlineData("home_z")]
    [InlineData("move")]
    [InlineData("move_to")]
    public async Task AcquireDirectAsync_ExpiredManualOrphan_ReclaimsWithUnknownAuditWithoutReplay(string operation)
    {
        await using AppDbContext db = CreateContext();
        PrinterActuationLease previous = await SeedBarrierAsync(db, operation, DateTime.UtcNow.AddMinutes(-6));
        PrinterPhysicalActuationService service = CreateActuation(db);

        PrinterActuationResult acquired = await service.AcquireDirectAsync(printerId, userId.ToString(), "move");

        Assert.True(acquired.Success);
        Assert.NotNull(acquired.Lease);
        Assert.NotEqual(previous.CommandId, acquired.Lease.CommandId);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        Assert.Equal(acquired.Lease.CommandId, state.PhysicalControlCommandId);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        QueueOperationAudit audit = Assert.Single(await db.QueueOperationAudits
            .Where(row => row.ReasonCode == "direct_manual_command_expired").ToListAsync());
        Assert.Equal(QueueAuditOutcomes.Unknown, audit.Outcome);
        Assert.Single(await db.QueueDispatchOutbox.Where(row => row.EventType == PrinterPhysicalActuationService.EventTypeStarted).ToListAsync());
        Assert.False(await db.QueueDispatchOutbox.AnyAsync(row => row.EventType == PrinterPhysicalActuationService.EventTypeCompleted));
        printers.Verify(service => service.SendHomeAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(service => service.MoveAsync(It.IsAny<Guid>(), It.IsAny<double?>(), It.IsAny<double?>(),
            It.IsAny<double?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("current")]
    [InlineData("shutdown-grace")]
    [InlineData("missing-start")]
    [InlineData("attempt-bound")]
    [InlineData("unrelated")]
    [InlineData("active-attempt")]
    [InlineData("active-job-pointer")]
    [InlineData("active-job")]
    public async Task AcquireDirectAsync_NonReclaimableFence_PreservesOwnership(string condition)
    {
        await using AppDbContext db = CreateContext();
        DateTime? started = condition switch
        {
            "current" => DateTime.UtcNow,
            "shutdown-grace" => DateTime.UtcNow.AddMinutes(-5).AddSeconds(-15),
            "missing-start" => null,
            _ => DateTime.UtcNow.AddMinutes(-10),
        };
        string operation = condition == "unrelated" ? "printer_file_delete" : "home";
        PrinterActuationLease previous = await SeedBarrierAsync(db, operation, started,
            condition == "attempt-bound" ? Guid.NewGuid() : null);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        if (condition == "active-attempt")
        {
            state.ActiveDispatchAttemptId = Guid.NewGuid();
        }
        else if (condition == "active-job-pointer")
        {
            state.ActiveJobId = Guid.NewGuid();
        }
        else if (condition == "active-job")
        {
            db.PrintJobs.Add(new PrintJob
            {
                Id = Guid.NewGuid(),
                Name = "Active job",
                AssignedPrinterId = printerId,
                Status = PrintJobStatus.Printing,
            });
        }

        await db.SaveChangesAsync();
        PrinterActuationResult result = await CreateActuation(db).AcquireDirectAsync(printerId, userId.ToString(), "move");

        Assert.False(result.Success);
        Assert.Null(result.Lease);
        Assert.Equal(previous.CommandId, state.PhysicalControlCommandId);
        Assert.Equal(previous.AttemptId, state.PhysicalControlAttemptId);
        Assert.False(await db.QueueOperationAudits.AnyAsync(row => row.ReasonCode == "direct_manual_command_expired"));
        Assert.False(await db.QueueDispatchOutbox.AnyAsync());
    }

    [Theory]
    [InlineData("home")]
    [InlineData("move_to")]
    public async Task AcquireDirectAsync_ConcurrentExpiredReclaim_OnlyOneRevisionWins(string operation)
    {
        await using (AppDbContext seed = CreateContext())
        {
            await SeedBarrierAsync(seed, operation, DateTime.UtcNow.AddMinutes(-6));
        }

        await using AppDbContext first = CreateContext();
        await using AppDbContext stale = CreateContext();
        await first.PrinterDispatchStates.LoadAsync();
        await stale.PrinterDispatchStates.LoadAsync();

        PrinterActuationResult winner = await CreateActuation(first).AcquireDirectAsync(printerId, userId.ToString(), "move");
        PrinterActuationResult loser = await CreateActuation(stale).AcquireDirectAsync(printerId, userId.ToString(), "home");

        Assert.True(winner.Success);
        Assert.NotNull(winner.Lease);
        Assert.Equal(PrinterActuationResultCode.ConcurrencyConflict, loser.Code);
        Assert.Null(loser.Lease);
        await using AppDbContext verify = CreateContext();
        Assert.Equal(winner.Lease.CommandId, (await verify.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
        Assert.Single(await verify.QueueOperationAudits.Where(row => row.ReasonCode == "direct_manual_command_expired").ToListAsync());
        Assert.Single(await verify.QueueDispatchOutbox.Where(row => row.EventType == PrinterPhysicalActuationService.EventTypeStarted).ToListAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteDirectAsync_ExpiredPriorSender_CannotClearSuccessor(bool unknown)
    {
        PrinterActuationLease previous;
        await using (AppDbContext seed = CreateContext())
        {
            previous = await SeedBarrierAsync(seed, "home", DateTime.UtcNow.AddMinutes(-6));
        }

        await using AppDbContext successorDb = CreateContext();
        PrinterActuationResult successor = await CreateActuation(successorDb).AcquireDirectAsync(printerId, userId.ToString(), "move");
        Assert.NotNull(successor.Lease);
        await using (AppDbContext lateDb = CreateContext())
        {
            if (unknown)
            {
                await CreateActuation(lateDb).MarkDirectUnknownAsync(previous, "late_response");
            }
            else
            {
                await CreateActuation(lateDb).CompleteDirectAsync(previous, true);
            }
        }

        await using AppDbContext verify = CreateContext();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync();
        Assert.Equal(successor.Lease.CommandId, state.PhysicalControlCommandId);
        Assert.Equal("move", state.PhysicalControlOperation);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        Assert.False(await verify.QueueDispatchOutbox.AnyAsync(row =>
            row.EventType == PrinterPhysicalActuationService.EventTypeCompleted ||
            row.EventType == PrinterPhysicalActuationService.EventTypeUnknown));
    }

    private async Task<PrinterActuationLease> SeedBarrierAsync(
        AppDbContext db, string operation, DateTime? started, Guid? attemptId = null)
    {
        var lease = new PrinterActuationLease(Guid.NewGuid(), printerId, attemptId, operation, userId.ToString());
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.PhysicalControlCommandId = lease.CommandId;
        state.PhysicalControlAttemptId = attemptId;
        state.PhysicalControlOperation = operation;
        state.PhysicalControlActorSubject = userId.ToString();
        state.PhysicalControlStartedAtUtc = started;
        await db.SaveChangesAsync();
        return lease;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MarkDirectUnknownAsync_UnrelatedOrAttemptBoundCommand_PreservesFence(bool attemptBound)
    {
        await using AppDbContext db = CreateContext();
        Guid commandId = Guid.NewGuid();
        Guid? attemptId = attemptBound ? Guid.NewGuid() : null;
        string operation = attemptBound ? "home" : "printer_file_delete";
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.PhysicalControlCommandId = commandId;
        state.PhysicalControlAttemptId = attemptId;
        state.PhysicalControlOperation = operation;
        await db.SaveChangesAsync();
        await CreateActuation(db).MarkDirectUnknownAsync(
            new PrinterActuationLease(commandId, printerId, attemptId, operation, userId.ToString()), "response_lost");
        Assert.Equal(commandId, state.PhysicalControlCommandId);
        Assert.Equal(attemptId, state.PhysicalControlAttemptId);
        Assert.True(state.PhysicalControlRequiresReconciliation);
    }

    [Theory]
    [InlineData("set_temperature")]
    [InlineData("set_fan_speed")]
    [InlineData("set_speed_factor")]
    [InlineData("set_flow_factor")]
    public async Task MarkDirectUnknownAsync_IdleSetpoint_ReleasesFenceSoNextPresetSucceeds(string operation)
    {
        // Issue #3495: an unknown idle set_temperature retained the barrier forever, so the next
        // Heat preset failed with "Another physical operation owns the printer barrier."
        await using AppDbContext db = CreateContext();
        PrinterPhysicalActuationService actuation = CreateActuation(db);
        PrinterActuationResult first = await actuation.AcquireDirectAsync(printerId, userId.ToString(), operation);
        Assert.NotNull(first.Lease);

        await actuation.MarkDirectUnknownAsync(first.Lease, "response_lost");

        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        Assert.Null(state.PhysicalControlCommandId);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        await using AppDbContext nextDb = CreateContext();
        PrinterActuationResult next = await CreateActuation(nextDb).AcquireDirectAsync(printerId, userId.ToString(), "set_temperature");
        Assert.True(next.Success);
    }

    [Theory]
    [InlineData("set_temperature", "set_temperature", true)]
    [InlineData("set_fan_speed", "set_temperature", true)]
    [InlineData("set_speed_factor", "set_temperature", true)]
    [InlineData("set_flow_factor", "set_temperature", true)]
    [InlineData("set_temperature", "home", true)]
    [InlineData("set_temperature", "set_temperature", false)]
    [InlineData("set_fan_speed", "set_temperature", false)]
    [InlineData("set_speed_factor", "set_temperature", false)]
    [InlineData("set_flow_factor", "set_temperature", false)]
    public async Task AcquireDirectAsync_LeakedUnknownSetpointFence_IsReclaimedWithUnknownAudit(
        string leakedOperation, string nextOperation, bool settled)
    {
        await using AppDbContext db = CreateContext();
        DateTime started = settled ? DateTime.UtcNow.AddSeconds(-5) : DateTime.UtcNow.AddMinutes(-6);
        PrinterActuationLease leaked = await SeedBarrierAsync(db, leakedOperation, started);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.PhysicalControlRequiresReconciliation = settled;
        await db.SaveChangesAsync();

        PrinterActuationResult acquired = await CreateActuation(db).AcquireDirectAsync(printerId, userId.ToString(), nextOperation);

        Assert.True(acquired.Success);
        Assert.NotNull(acquired.Lease);
        Assert.NotEqual(leaked.CommandId, acquired.Lease.CommandId);
        Assert.Equal(acquired.Lease.CommandId, state.PhysicalControlCommandId);
        Assert.False(state.PhysicalControlRequiresReconciliation);
        QueueOperationAudit audit = Assert.Single(await db.QueueOperationAudits
            .Where(row => row.ReasonCode == "direct_setpoint_command_reclaimed").ToListAsync());
        Assert.Equal(QueueAuditOutcomes.Unknown, audit.Outcome);
        Assert.Single(await db.QueueDispatchOutbox.Where(row => row.EventType == PrinterPhysicalActuationService.EventTypeStarted).ToListAsync());
        Assert.False(await db.QueueDispatchOutbox.AnyAsync(row =>
            row.EventType == PrinterPhysicalActuationService.EventTypeCompleted ||
            row.EventType == PrinterPhysicalActuationService.EventTypeUnknown));
    }

    [Theory]
    [InlineData("in-flight")]
    [InlineData("attempt-bound")]
    [InlineData("active-attempt")]
    [InlineData("active-job-pointer")]
    [InlineData("active-job")]
    public async Task AcquireDirectAsync_LiveOrBoundSetpointFence_PreservesOwnership(string condition)
    {
        await using AppDbContext db = CreateContext();
        PrinterActuationLease previous = await SeedBarrierAsync(db, "set_temperature", DateTime.UtcNow,
            condition == "attempt-bound" ? Guid.NewGuid() : null);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.PhysicalControlRequiresReconciliation = condition != "in-flight";
        if (condition == "active-job-pointer")
        {
            state.ActiveJobId = Guid.NewGuid();
        }
        else if (condition == "active-attempt")
        {
            state.ActiveDispatchAttemptId = Guid.NewGuid();
        }
        else if (condition == "active-job")
        {
            db.PrintJobs.Add(new PrintJob
            {
                Id = Guid.NewGuid(),
                Name = "Active job",
                AssignedPrinterId = printerId,
                Status = PrintJobStatus.Printing,
            });
        }

        await db.SaveChangesAsync();
        PrinterActuationResult result = await CreateActuation(db).AcquireDirectAsync(printerId, userId.ToString(), "set_temperature");

        Assert.False(result.Success);
        Assert.Equal(previous.CommandId, state.PhysicalControlCommandId);
        Assert.False(await db.QueueOperationAudits.AnyAsync(row => row.ReasonCode == "direct_setpoint_command_reclaimed"));
    }

    private async Task AssertBarrierBlocksCompetitorAsync()
    {
        await using AppDbContext db = CreateContext();
        Assert.NotNull((await db.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId);
        PrinterActuationResult competing = await CreateActuation(db).AcquireDirectAsync(printerId, userId.ToString(), "move");
        Assert.Equal(PrinterActuationResultCode.FenceConflict, competing.Code);
        Assert.Null(competing.Lease);
    }

    private AppDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connectionString).Options);

    private PrinterPhysicalActuationService CreateActuation(AppDbContext db) =>
        new(db, new DbOutboxSequenceAllocator(), authorization.Object, NullLogger<PrinterPhysicalActuationService>.Instance);

    private OperatorPrintControlService CreateControls(TimeProvider? clock = null)
    {
        var factory = new Mock<IDbContextFactory<AppDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(CreateContext);
        return new OperatorPrintControlService(
            factory.Object, printers.Object, authorization.Object, new DbOutboxSequenceAllocator(),
            NullLogger<OperatorPrintControlService>.Instance, clock, completionReferences, verifier);
    }

    private PrintersController CreateCompletionController(AppDbContext db, ClaimsPrincipal? user = null)
    {
        PrintersController controller = CreateController(db);
        if (user is not null)
        {
            controller.HttpContext.User = user;
        }

        controller.HttpContext.RequestServices = new ServiceCollection()
            .AddSingleton(completionReferences)
            .AddSingleton(verifier)
            .BuildServiceProvider();
        return controller;
    }

    private PrintersController CreateController(
        AppDbContext db, TimeProvider? clock = null, IPrinterPhysicalActuationService? actuation = null)
    {
        PrintersController controller = PrintersControllerControlGuardsTests.CreateController(
            printers, new Mock<IPrinterStatusCacheReader>(), out _, timeProvider: clock,
            realActuation: actuation ?? CreateActuation(db),
            operatorControls: CreateControls(clock));
        controller.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "test"));
        return controller;
    }
}
