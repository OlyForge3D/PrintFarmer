using System.Security.Claims;
using System.Text.Json;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Tests.Dispatch;
using Farm.Modules.PrintQueue.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Farm.Web.Api.Tests.Dispatch;

/// <summary>Regression coverage for the indeterminate dispatch recovery escape hatch.</summary>
public sealed class DispatchRecoveryServiceTests : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 9, 24, 18, 0, 0, TimeSpan.Zero);
    private const string ConfirmFileName = "usb/PUG_v4_part.gcode";

    private readonly SqliteConnection _keepAlive;
    private readonly string _connectionString;
    private readonly FixedTimeProvider _clock = new(Now);

    public DispatchRecoveryServiceTests()
    {
        _connectionString = $"Data Source=file:dispatch_recovery_{Guid.NewGuid():N}?mode=memory&cache=shared;Foreign Keys=False";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
    }

    public async ValueTask DisposeAsync()
    {
        await _keepAlive.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverAsync_IndeterminateClaim_ReleasesStateAndPersistsAudit()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        DispatchRecoveryService sut = CreateRecoveryService(CreateContext());
        DateTime clientReportedAtUtc = Now.AddMinutes(-3).UtcDateTime;

        DispatchRecoveryResult result = await sut.RecoverAsync(
            fixture.PrinterId,
            "operator-1",
            fixture.StateRevision,
            RevisionETag.EncodeQuoted(fixture.StateRevision),
            "recover-success",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = fixture.AttemptRevision,
                PhysicalCheckConfirmed = true,
                SenderIsolationConfirmed = false,
                ClientReportedAtUtc = clientReportedAtUtc,
                Note = "physically empty",
            },
            "corr-1",
            CancellationToken.None);

        result.StatusCode.Should().Be(StatusCodes.Status200OK);
        result.ETag.Should().NotBeNullOrWhiteSpace();
        using JsonDocument body = JsonDocument.Parse(result.BodyJson);
        body.RootElement.GetProperty("hasIndeterminateClaim").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("recoveryAuditId").GetGuid().Should().NotBeEmpty();

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId);
        PrintJob job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        QueueDispatchOutbox start = await verify.QueueDispatchOutbox.SingleAsync(o => o.Id == fixture.StartOutboxId);
        QueueDispatchOutbox control = await verify.QueueDispatchOutbox.SingleAsync(o => o.Id == fixture.ControlOutboxId);
        BedClearCommandRecord bedClear = await verify.BedClearCommandRecords.SingleAsync(r => r.Id == fixture.BedClearRecordId);
        DispatchRecoveryJournalEntry journal = await verify.DispatchRecoveryJournalEntries.SingleAsync();

        attempt.Outcome.Should().Be(DispatchAttemptOutcome.OperatorRecovered);
        attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Terminal);
        attempt.IsRetryable.Should().BeFalse();
        attempt.RequiresReconciliation.Should().BeFalse();
        attempt.TerminalAtUtc.Should().Be(Now.UtcDateTime);

        // The record must reflect an unverified attestation, never a claimed physical inspection.
        attempt.ErrorDetail.Should().Contain("asserted").And.Contain("did not independently verify")
            .And.NotContainEquivalentOf("physically checked");
        (await verify.JobStateHistories.SingleAsync(h => h.JobId == fixture.JobId && h.ToState == nameof(PrintJobStatus.Queued)))
            .Notes.Should().Contain("not independently verified").And.NotContainEquivalentOf("physical check");
        job.Status.Should().Be(PrintJobStatus.Queued);
        job.BlockedReasonCode.Should().Be(JobBlockedReasonCode.OperatorRecoveryRequired);
        job.AssignedPrinterId.Should().Be(fixture.PrinterId);
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.PhysicalControlCommandId.Should().BeNull();
        start.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        start.FailureCode.Should().Be("operator_recovery");
        control.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        control.FailureCode.Should().Be("superseded_by_operator_recovery");
        bedClear.Status.Should().Be(BedClearCommandStatus.Rejected);
        journal.Transition.Should().Be(DispatchRecoveryService.TransitionAccepted);
        journal.ActorRecordedAtUtc.Should().Be(Now.UtcDateTime);
        journal.ServerRecordedAtUtc.Should().Be(Now.UtcDateTime);
        journal.ClientReportedAtUtc.Should().Be(clientReportedAtUtc);
        journal.ResponseETag.Should().Be(result.ETag);
        journal.ResponseBodyJson.Should().Be(result.BodyJson);
        (await verify.QueueDispatchOutbox.AnyAsync(o => o.EventType == DispatchClaimService.EventTypeDispatchOperatorRecovered))
            .Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverAsync_SameIdempotencyKey_ReplaysOrRejectsFingerprintReuse()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        await using AppDbContext db = CreateContext();
        DispatchRecoveryService sut = CreateRecoveryService(db);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = fixture.AttemptId,
            ClaimRevision = fixture.AttemptRevision,
            PhysicalCheckConfirmed = true,
        };

        DispatchRecoveryResult first = await RecoverAsync(sut, fixture, "same-key", request);
        DispatchRecoveryResult replay = await RecoverAsync(sut, fixture, "same-key", request);
        request.Note = "different";
        DispatchRecoveryResult reused = await RecoverAsync(sut, fixture, "same-key", request);

        replay.StatusCode.Should().Be(first.StatusCode);
        replay.ETag.Should().Be(first.ETag);
        replay.BodyJson.Should().Be(first.BodyJson);
        reused.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(reused).Should().Be("idempotency_key_reused");
        (await db.DispatchRecoveryJournalEntries.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(1, PrintJobStatus.Completed, DispatchClaimService.EventTypeJobCompleted)]
    [InlineData(2, PrintJobStatus.Queued, DispatchClaimService.EventTypeJobCopyCompleted)]
    public async Task RecoverAsync_ConfirmedFinishedCopy_CountsOnceWithoutClearingBedOrClaimingBackendAcceptance(
        int copies, PrintJobStatus expectedStatus, string expectedEvent)
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: false, copies: copies);
        await using AppDbContext db = CreateContext();
        DispatchRecoveryService sut = CreateRecoveryService(db);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = fixture.AttemptId,
            ClaimRevision = fixture.AttemptRevision,
            PhysicalCheckConfirmed = true,
            CompletedPrintConfirmed = true,
        };
        DispatchRecoveryResult denied = await RecoverAsync(sut, fixture, "unfenced", request);
        JsonError(denied).Should().Be(DispatchRecoveryService.TransitionRejectedSenderIsolationRequired);
        request.SenderIsolationConfirmed = true;
        DispatchRecoveryResult result = await RecoverAsync(sut, fixture, "finished", request);
        result.StatusCode.Should().Be(StatusCodes.Status200OK);
        (await RecoverAsync(sut, fixture, "finished", request)).Should().Be(result);
        request.CompletedPrintConfirmed = false;
        JsonError(await RecoverAsync(sut, fixture, "finished", request)).Should().Be("idempotency_key_reused");

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync();
        job.CompletedCopies.Should().Be(1);
        job.Status.Should().Be(expectedStatus);
        if (copies == 1)
        {
            job.ActualEndTime.Should().Be(Now.UtcDateTime);
        }
        else
        {
            job.BlockedReasonCode.Should().Be(JobBlockedReasonCode.OperatorRecoveryRequired);
        }

        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync();
        attempt.Outcome.Should().Be(DispatchAttemptOutcome.OperatorRecovered);
        attempt.BackendAcceptedAtUtc.Should().BeNull();
        attempt.BackendSenderSettledAtUtc.Should().BeNull();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        state.BedPreConfirmed.Should().BeFalse();
        (await verify.QueueDispatchOutbox.CountAsync(row => row.EventType == expectedEvent)).Should().Be(1);
        (await verify.QueueDispatchOutbox.AnyAsync(row => row.Status == QueueOutboxEventStatus.Pending &&
            (row.EventType == BedClearAcknowledgementService.BackendStartCommandEventType ||
             row.EventType == BackendControlCommandConsumerService.EventType))).Should().BeFalse();
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoverAsync_SameCompleteEpoch_OtherJobNeedsNewClearanceForStatusAndClaim(bool finishedCopy)
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true, copies: 2);
        await using AppDbContext db = CreateContext();
        db.BedClearEvaluations.Add(new BedClearEvaluation
        {
            Id = Guid.NewGuid(),
            PrinterId = fixture.PrinterId,
            SourceAcknowledgementId = Guid.NewGuid(),
            AcknowledgedAtUtc = Now.AddMinutes(-35).UtcDateTime,
            AcknowledgedBySubject = "operator-1",
            ConfirmsPrinterBedClear = true,
        });
        await db.SaveChangesAsync();
        DispatchRecoveryResult recovery = await RecoverAsync(CreateRecoveryService(db), fixture, "release", new DispatchRecoveryRequest
        {
            DispatchAttemptId = fixture.AttemptId,
            ClaimRevision = fixture.AttemptRevision,
            PhysicalCheckConfirmed = true,
            CompletedPrintConfirmed = finishedCopy,
        });
        recovery.StatusCode.Should().Be(StatusCodes.Status200OK);

        var other = new PrintJob
        {
            Id = Guid.NewGuid(),
            AssignedPrinterId = fixture.PrinterId,
            QueuePosition = 2,
            Status = PrintJobStatus.Queued,
            GcodeFile = new GcodeFile
            {
                Id = Guid.NewGuid(),
                Name = "other.gcode",
                FileName = "other.gcode",
                FilePath = "/gcode",
                FileHash = new string('a', 64),
            },
        };
        db.PrintJobs.Add(other);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var clock = new FixedTimeProvider(Now.AddSeconds(1));
        DateTime now = clock.GetUtcNow().UtcDateTime;
        var reader = new Mock<IPrinterStatusSnapshotReader>();
        reader.Setup(r => r.GetStatusSnapshot(fixture.PrinterId)).Returns(new PrinterStatusSnapshot(
            new PrinterStatusDto(fixture.PrinterId, true, "Complete"), now, now, "test", now.AddHours(-1)));
        var hub = new Mock<IHubContext<PrinterHub>> { DefaultValue = DefaultValue.Mock };
        var service = new AutoDispatchService(
            db, hub.Object, NullLogger<AutoDispatchService>.Instance, timeProvider: clock, statusReader: reader.Object);
        var claims = new DispatchClaimService(
            db, reader.Object, new DbOutboxSequenceAllocator(), NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(), timeProvider: clock);
        var request = new DispatchClaimRequest(other.Id, fixture.PrinterId, "operator-1", "Manual", null, null, null);

        (await service.GetStatusAsync(fixture.PrinterId)).State.Should().Be(nameof(AutoDispatchState.PendingReady));
        (await service.GetPrinterBedClearStatusAsync(fixture.PrinterId)).Confirmed.Should().BeFalse();
        (await claims.AcquireClaimAsync(request)).ErrorCode.Should().Be("printer_busy_telemetry");
        (await db.QueueDispatchAttempts.AnyAsync(a => a.PrintJobId == other.Id)).Should().BeFalse();

        await service.MarkPrinterBedClearAsync(fixture.PrinterId, "operator-1");
        (await service.GetStatusAsync(fixture.PrinterId)).State.Should().Be(nameof(AutoDispatchState.None));
        (await service.GetPrinterBedClearStatusAsync(fixture.PrinterId)).Confirmed.Should().BeTrue();
        (await claims.AcquireClaimAsync(request)).Success.Should().BeTrue();
        (await db.QueueDispatchAttempts.CountAsync(a => a.PrintJobId == other.Id)).Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverAsync_ReplayWithNewIfMatch_ReplaysAndClientTimeIsFingerprinted()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        await using AppDbContext db = CreateContext();
        DispatchRecoveryService sut = CreateRecoveryService(db);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = fixture.AttemptId,
            ClaimRevision = fixture.AttemptRevision,
            PhysicalCheckConfirmed = true,
            ClientReportedAtUtc = Now.AddMinutes(-1).UtcDateTime,
        };

        DispatchRecoveryResult first = await RecoverAsync(sut, fixture, "replay-key", request);
        DispatchRecoveryResult replayWithStaleETag = await sut.RecoverAsync(
            fixture.PrinterId,
            "operator-1",
            fixture.StateRevision + 7,
            RevisionETag.EncodeQuoted(fixture.StateRevision + 7),
            "replay-key",
            request,
            null,
            CancellationToken.None);
        request.ClientReportedAtUtc = Now.UtcDateTime;
        DispatchRecoveryResult reused = await RecoverAsync(sut, fixture, "replay-key", request);

        first.StatusCode.Should().Be(StatusCodes.Status200OK);
        replayWithStaleETag.StatusCode.Should().Be(first.StatusCode);
        replayWithStaleETag.BodyJson.Should().Be(first.BodyJson);
        reused.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(reused).Should().Be("idempotency_key_reused");
        (await db.DispatchRecoveryJournalEntries.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(false, StatusCodes.Status400BadRequest, "physical_check_required", null, null)]
    [InlineData(true, StatusCodes.Status412PreconditionFailed, "rejected_stale", 99L, null)]
    [InlineData(true, StatusCodes.Status412PreconditionFailed, "rejected_stale", null, 99L)]
    public async Task RecoverAsync_InvalidPhysicalCheckOrStaleRevision_ReturnsExpectedError(
        bool physicalCheck,
        int expectedStatus,
        string expectedError,
        long? expectedStateRevision,
        long? claimRevision)
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        DispatchRecoveryService sut = CreateRecoveryService(CreateContext());

        DispatchRecoveryResult result = await sut.RecoverAsync(
            fixture.PrinterId,
            "operator-1",
            expectedStateRevision ?? fixture.StateRevision,
            RevisionETag.EncodeQuoted(fixture.StateRevision),
            $"key-{Guid.NewGuid():N}",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = claimRevision ?? fixture.AttemptRevision,
                PhysicalCheckConfirmed = physicalCheck,
            },
            null,
            CancellationToken.None);

        result.StatusCode.Should().Be(expectedStatus);
        JsonError(result).Should().Be(expectedError);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverAsync_NotIndeterminateClaim_ReturnsConflictAndJournalsDenial()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        await using (AppDbContext mutate = CreateContext())
        {
            QueueDispatchAttempt attempt = await mutate.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId);
            attempt.Outcome = DispatchAttemptOutcome.Accepted;
            attempt.RequiresReconciliation = false;
            await mutate.SaveChangesAsync();
        }

        DispatchRecoveryResult result = await CreateRecoveryService(CreateContext()).RecoverAsync(
            fixture.PrinterId,
            "operator-1",
            fixture.StateRevision,
            RevisionETag.EncodeQuoted(fixture.StateRevision),
            "not-indeterminate",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = fixture.AttemptRevision + 1,
                PhysicalCheckConfirmed = true,
            },
            null,
            CancellationToken.None);

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedNotIndeterminate);
        await using AppDbContext verify = CreateContext();
        (await verify.DispatchRecoveryJournalEntries.SingleAsync()).Transition
            .Should().Be(DispatchRecoveryService.TransitionRejectedNotIndeterminate);
    }

    [Theory]
    [InlineData(QueueOutboxEventStatus.Processing)]
    [InlineData(QueueOutboxEventStatus.Pending)]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverAsync_Observation_SupersedesWithoutBlockingOrDenying(QueueOutboxEventStatus status)
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true, observationStatus: status);
        await using AppDbContext db = CreateContext();

        DispatchRecoveryResult result = await RecoverAsync(
            CreateRecoveryService(db),
            fixture,
            "recover-observation",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = fixture.AttemptRevision,
                PhysicalCheckConfirmed = true,
            });

        result.StatusCode.Should().Be(StatusCodes.Status200OK);
        await using AppDbContext verify = CreateContext();
        (await verify.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        await VerifySupersededObservationAsync(verify, fixture);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverStaleLeasesAsync_CompletedJob_SupersedesObservationWithoutRejectionOrReplay()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(
            senderSettled: true, observationStatus: QueueOutboxEventStatus.Processing);
        await using (AppDbContext db = CreateContext())
        {
            (await db.PrintJobs.SingleAsync()).Status = PrintJobStatus.Completed;
            PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
            state.ActiveJobId = null;
            state.ActiveDispatchAttemptId = null;
            await db.SaveChangesAsync();
        }

        // No printer service is registered: a superseded receipt needs no backend access.
        await using ServiceProvider provider = CreateServiceProvider();
        using var consumer = new BackendControlCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendControlCommandConsumerService>.Instance,
            _clock);
        await consumer.RecoverStaleLeasesAsync(CancellationToken.None);
        await consumer.ProcessPendingAsync(CancellationToken.None);

        await using AppDbContext verify = CreateContext();
        await VerifySupersededObservationAsync(verify, fixture);
        (await verify.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Completed);
    }

    // Supersession closes only the receipt, not the original operator action.
    private static async Task VerifySupersededObservationAsync(AppDbContext db, RecoveryFixture fixture)
    {
        QueueDispatchOutbox receipt = await db.QueueDispatchOutbox.SingleAsync(o => o.Id == fixture.ControlOutboxId);
        receipt.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        receipt.FailureCode.Should().Be("observation_superseded");
        receipt.CompletedAtUtc.Should().Be(Now.UtcDateTime);
        receipt.RetryAfterUtc.Should().BeNull();
        (await db.QueueDispatchOutbox.AnyAsync(o => o.EventType == QueueLifecycleEventWriter.EventTypeControlRejected))
            .Should().BeFalse();
        (await db.QueueOperationAudits.AnyAsync(a => a.Outcome == QueueAuditOutcomes.Denied)).Should().BeFalse();
    }

    [Theory]
    [InlineData(LiveSenderKind.StartProcessing, "start_command_processing")]
    [InlineData(LiveSenderKind.ControlProcessing, "control_command_processing")]
    public async Task RecoverAsync_LiveSender_ReturnsConflictWithoutRelease(
        LiveSenderKind liveSenderKind,
        string expectedLiveSender)
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true, liveSenderKind: liveSenderKind);

        DispatchRecoveryResult result = await CreateRecoveryService(CreateContext()).RecoverAsync(
            fixture.PrinterId,
            "operator-1",
            fixture.StateRevision,
            RevisionETag.EncodeQuoted(fixture.StateRevision),
            $"live-{liveSenderKind}",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = fixture.AttemptRevision,
                PhysicalCheckConfirmed = true,
            },
            null,
            CancellationToken.None);

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedSenderLive);
        using JsonDocument body = JsonDocument.Parse(result.BodyJson);
        body.RootElement.GetProperty("liveSender").GetString().Should().Be(expectedLiveSender);
        await using AppDbContext verify = CreateContext();
        (await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId))
            .ActiveDispatchAttemptId.Should().Be(fixture.AttemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoverAsync_NoSenderSettlement_RequiresIsolationButAcceptsConfirmedIsolation()
    {
        RecoveryFixture denied = await SeedIndeterminateClaimAsync(senderSettled: false);
        DispatchRecoveryResult denial = await RecoverAsync(
            CreateRecoveryService(CreateContext()),
            denied,
            "isolation-denied",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = denied.AttemptId,
                ClaimRevision = denied.AttemptRevision,
                PhysicalCheckConfirmed = true,
                SenderIsolationConfirmed = false,
            });

        denial.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(denial).Should().Be(DispatchRecoveryService.TransitionRejectedSenderIsolationRequired);

        RecoveryFixture accepted = await SeedIndeterminateClaimAsync(senderSettled: false);
        DispatchRecoveryResult success = await RecoverAsync(
            CreateRecoveryService(CreateContext()),
            accepted,
            "isolation-accepted",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = accepted.AttemptId,
                ClaimRevision = accepted.AttemptRevision,
                PhysicalCheckConfirmed = true,
                SenderIsolationConfirmed = true,
            });

        success.StatusCode.Should().Be(StatusCodes.Status200OK);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RecoveryBlockedJob_GateAndFilterRejectUntilClearSucceeds()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        DispatchRecoveryResult recovered = await RecoverAsync(
            CreateRecoveryService(CreateContext()),
            fixture,
            "block-clear",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = fixture.AttemptRevision,
                PhysicalCheckConfirmed = true,
            });
        recovered.StatusCode.Should().Be(StatusCodes.Status200OK);

        await using (AppDbContext blockedContext = CreateContext())
        {
            DispatchClaimResult blocked = await CreateClaim(blockedContext).AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                null,
                null,
                null));
            blocked.Success.Should().BeFalse();
            blocked.ErrorCode.Should().Be("operator_recovery_required");
            (await blockedContext.PrintJobs.WhereNotOperatorRecoveryBlocked().AnyAsync(j => j.Id == fixture.JobId))
                .Should().BeFalse();
        }

        await using (AppDbContext clearContext = CreateContext())
        {
            DispatchRecoveryService sut = CreateRecoveryService(clearContext);
            PrintJob blockedJob = await clearContext.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
            (await sut.ClearRecoveryBlockAsync(fixture.JobId, "operator-1", blockedJob.Revision + 1, CancellationToken.None))
                .StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
            (await sut.ClearRecoveryBlockAsync(Guid.NewGuid(), "operator-1", 1, CancellationToken.None))
                .StatusCode.Should().Be(StatusCodes.Status404NotFound);
            DispatchRecoveryResult cleared = await sut.ClearRecoveryBlockAsync(
                fixture.JobId,
                "operator-1",
                blockedJob.Revision,
                CancellationToken.None);
            cleared.StatusCode.Should().Be(StatusCodes.Status200OK);
            JsonError(await sut.ClearRecoveryBlockAsync(fixture.JobId, "operator-1", blockedJob.Revision, CancellationToken.None))
                .Should().Be("job_not_recovery_blocked");
        }

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.BlockedReasonCode.Should().BeNull();
        (await verify.PrintJobs.WhereNotOperatorRecoveryBlocked().AnyAsync(j => j.Id == fixture.JobId))
            .Should().BeTrue();
        (await verify.QueueDispatchOutbox.AnyAsync(o => o.EventType == DispatchClaimService.EventTypeDispatchRecoveryCleared))
            .Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ScanOnceAsync_MoreClaimsThanPageSize_RaisesMarkersForEveryClaim()
    {
        DateTime claimedAt = Now.AddHours(-2).UtcDateTime;
        for (int i = 0; i < 3; i++)
        {
            _ = await SeedIndeterminateClaimAsync(senderSettled: true, claimedAtUtc: claimedAt.AddMinutes(i));
        }

        DispatchEscalationOptions policy = new()
        {
            PolicyRevision = 1,
            OperationalAfter = TimeSpan.FromMinutes(15),
            CriticalAfter = TimeSpan.FromHours(1),
            HardLimitAfter = TimeSpan.FromHours(24),
        };
        await using ServiceProvider provider = CreateServiceProvider();
        var service = new DispatchEscalationService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(policy),
            _clock,
            NullLogger<DispatchEscalationService>.Instance)
        {
            ScanBatchSize = 1,
        };

        (await service.ScanOnceAsync(CancellationToken.None)).Should().Be(9);
        (await service.ScanOnceAsync(CancellationToken.None)).Should().Be(0);
        await using AppDbContext verify = CreateContext();
        (await verify.DispatchEscalationMarkers.Select(m => m.DispatchAttemptId).Distinct().CountAsync()).Should().Be(3);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ScanOnceAsync_DueClaim_RaisesMarkersOnceAndPolicyRevisionBumpRaisesAgain()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true, claimedAtUtc: Now.AddHours(-2).UtcDateTime);
        DispatchEscalationOptions policy = new()
        {
            PolicyRevision = 1,
            OperationalAfter = TimeSpan.FromMinutes(15),
            CriticalAfter = TimeSpan.FromHours(1),
            HardLimitAfter = TimeSpan.FromHours(24),
        };
        await using ServiceProvider provider = CreateServiceProvider();
        var service = new DispatchEscalationService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(policy),
            _clock,
            NullLogger<DispatchEscalationService>.Instance);

        (await service.ScanOnceAsync(CancellationToken.None)).Should().Be(3);
        (await service.ScanOnceAsync(CancellationToken.None)).Should().Be(0);
        policy.PolicyRevision = 2;
        (await service.ScanOnceAsync(CancellationToken.None)).Should().Be(3);

        await using AppDbContext verify = CreateContext();
        (await verify.DispatchEscalationMarkers.CountAsync()).Should().Be(6);
        (await verify.QueueDispatchOutbox.CountAsync(o => o.EventType == DispatchClaimService.EventTypeDispatchIndeterminateEscalated))
            .Should().Be(6);
        (await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId))
            .ActiveDispatchAttemptId.Should().Be(fixture.AttemptId);
        (await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Starting);
        (await verify.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId)).Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task SaveChanges_DispatchEvidenceMutatedOrDeleted_Throws()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        _ = await RecoverAsync(
            CreateRecoveryService(CreateContext()),
            fixture,
            "immutability",
            new DispatchRecoveryRequest
            {
                DispatchAttemptId = fixture.AttemptId,
                ClaimRevision = fixture.AttemptRevision,
                PhysicalCheckConfirmed = true,
            });
        await using (AppDbContext journalContext = CreateContext())
        {
            DispatchRecoveryJournalEntry journal = await journalContext.DispatchRecoveryJournalEntries.SingleAsync();
            journal.Note = "tamper";
            await journalContext.Invoking(context => context.SaveChangesAsync())
                .Should().ThrowAsync<InvalidOperationException>()
                .WithMessage("Dispatch recovery journal and escalation markers are append-only evidence.");
        }

        RecoveryFixture escalation = await SeedIndeterminateClaimAsync(senderSettled: true, claimedAtUtc: Now.AddHours(-2).UtcDateTime);
        await using ServiceProvider provider = CreateServiceProvider();
        var service = new DispatchEscalationService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DispatchEscalationOptions()),
            _clock,
            NullLogger<DispatchEscalationService>.Instance);
        (await service.ScanOnceAsync(CancellationToken.None)).Should().BeGreaterThan(0);
        await using AppDbContext markerContext = CreateContext();
        DispatchEscalationMarker marker = await markerContext.DispatchEscalationMarkers.FirstAsync(m => m.DispatchAttemptId == escalation.AttemptId);
        markerContext.DispatchEscalationMarkers.Remove(marker);
        await markerContext.Invoking(context => context.SaveChangesAsync())
            .Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Dispatch recovery journal and escalation markers are append-only evidence.");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_PrinterRunningTheClaimedFile_AdvancesToPrintingWithAudit()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        PrinterStatusDto live = Printing("PUG_v4_part.gcode");

        using (JsonDocument offer = JsonDocument.Parse((await CreateRecoveryService(CreateContext(), live)
            .GetReconciliationAsync(fixture.PrinterId, recoveryPermission: true, CancellationToken.None)).BodyJson))
        {
            offer.RootElement.GetProperty("printingMatchFileName").GetString().Should().Be("PUG_v4_part.gcode");
        }

        DispatchRecoveryResult result = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), live), fixture, "confirm-ok");

        result.StatusCode.Should().Be(StatusCodes.Status200OK);
        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId);
        PrintJob job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        DispatchRecoveryJournalEntry journal = await verify.DispatchRecoveryJournalEntries.SingleAsync();

        attempt.Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
        attempt.RequiresReconciliation.Should().BeFalse();
        attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.PostAccept);
        job.Status.Should().Be(PrintJobStatus.Printing);
        state.ActiveDispatchAttemptId.Should().Be(fixture.AttemptId, "the print still owns the printer");
        state.ActiveJobId.Should().Be(fixture.JobId);
        state.PhysicalControlCommandId.Should().BeNull();
        state.PhysicalControlRequiresReconciliation.Should().BeFalse();
        (await verify.QueueDispatchOutbox.SingleAsync(o => o.Id == fixture.StartOutboxId)).Status
            .Should().Be(QueueOutboxEventStatus.Published, "the start must never be replayed");
        (await verify.BedClearCommandRecords.SingleAsync(r => r.Id == fixture.BedClearRecordId)).Status
            .Should().Be(BedClearCommandStatus.Accepted);
        (await verify.JobStateHistories.SingleAsync(h => h.JobId == fixture.JobId && h.ToState == nameof(PrintJobStatus.Printing)))
            .Notes.Should().Contain("operator confirmed").And.Contain("not independently verified");
        (await verify.QueueOperationAudits.SingleAsync(a => a.DispatchAttemptId == fixture.AttemptId)).ReasonCode
            .Should().Be("operator_confirmed_active");
        (await verify.QueueDispatchOutbox.AnyAsync(o => o.EventType == DispatchClaimService.EventTypeReconciliationAccepted))
            .Should().BeTrue();
        journal.Transition.Should().Be(DispatchRecoveryService.TransitionAccepted);
        journal.ActorSubject.Should().Be("operator-1");
        DispatchRecoveryService.ToAuditDto(journal).ActivePrintConfirmed.Should().BeTrue();
        DispatchRecoveryService.ToAuditDto(journal).PhysicalCheckConfirmed.Should().BeFalse();
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("other.gcode", "printing", true)]
    [InlineData("PUG_v4_part.gcode", "idle", true)]
    [InlineData("PUG_v4_part.gcode", "printing", false)]
    public async Task ConfirmStartedAsync_PrinterNotRunningTheClaimedFile_RejectsAndKeepsTheClaim(
        string fileName, string printerState, bool online)
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        PrinterStatusDto live = Printing(fileName, printerState) with { IsOnline = online };

        DispatchRecoveryResult result = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), live), fixture, "confirm-no-match");

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedNotPrintingMatch);
        await using AppDbContext verify = CreateContext();
        (await verify.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId)).Outcome
            .Should().Be(DispatchAttemptOutcome.Unknown);
        (await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Starting);
        (await verify.DispatchRecoveryJournalEntries.SingleAsync()).Transition
            .Should().Be(DispatchRecoveryService.TransitionRejectedNotPrintingMatch);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_StaleRevisionOrLiveSender_RejectsWithoutChange()
    {
        RecoveryFixture stale = await SeedIndeterminateClaimAsync(senderSettled: true);
        DispatchRecoveryResult staleResult = await CreateRecoveryService(CreateContext(), Printing("PUG_v4_part.gcode")).ConfirmStartedAsync(
            stale.PrinterId, "operator-1", stale.StateRevision, "confirm-stale",
            new DispatchConfirmStartedRequest { DispatchAttemptId = stale.AttemptId, ClaimRevision = stale.AttemptRevision + 1 },
            null, CancellationToken.None);
        staleResult.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);

        RecoveryFixture live = await SeedIndeterminateClaimAsync(senderSettled: true, liveSenderKind: LiveSenderKind.StartProcessing);
        DispatchRecoveryResult liveResult = await ConfirmStartedAsync(
            CreateRecoveryService(CreateContext(), Printing("PUG_v4_part.gcode")), live, "confirm-live");
        liveResult.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(liveResult).Should().Be(DispatchRecoveryService.TransitionRejectedSenderLive);

        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.Where(j => j.Id == stale.JobId || j.Id == live.JobId).Select(j => j.Status).ToListAsync())
            .Should().OnlyContain(status => status == PrintJobStatus.Starting);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_UnsettledStartSender_IsNotOfferedAndKeepsTheStartFence()
    {
        // A start that has not settled could still arrive after this print and begin another copy.
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: false);
        PrinterStatusDto live = Printing("PUG_v4_part.gcode");

        await AssertNotOfferedAsync(fixture, live);
        DispatchRecoveryResult result = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), live), fixture, "confirm-unsettled");

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedSenderLive);
        await AssertClaimUnchangedAsync(fixture);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_DirectControlInFlight_RejectsAsSenderLive()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(
            senderSettled: true, observationStatus: QueueOutboxEventStatus.Processing);
        await using (AppDbContext seed = CreateContext())
        {
            QueueDispatchOutbox observation = await seed.QueueDispatchOutbox.SingleAsync(o => o.Id == fixture.ControlOutboxId);
            observation.FailureCode = "abort_in_flight";
            observation.CreatedAtUtc = _clock.GetUtcNow().UtcDateTime;
            await seed.SaveChangesAsync();
        }

        DispatchRecoveryResult result = await ConfirmStartedAsync(
            CreateRecoveryService(CreateContext(), Printing("PUG_v4_part.gcode")), fixture, "confirm-direct");

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedSenderLive);
        await AssertClaimUnchangedAsync(fixture);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_PrinterEndpointChangedSinceClaim_IsNotOfferedAndRejects()
    {
        // The status read would reach the replacement printer, whose same-named print proves nothing.
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        await using (AppDbContext seed = CreateContext())
        {
            Printer printer = await seed.Printers.SingleAsync(p => p.Id == fixture.PrinterId);
            printer.ServerUrl = "http://replacement-printer.local";
            await seed.SaveChangesAsync();
        }

        PrinterStatusDto live = Printing("PUG_v4_part.gcode");
        await AssertNotOfferedAsync(fixture, live);
        DispatchRecoveryResult result = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), live), fixture, "confirm-moved");

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedPrinterChanged);
        await AssertClaimUnchangedAsync(fixture);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_EndpointChangedAndRestoredDuringTheRead_Rejects()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .Returns(async (Guid id, CancellationToken _) =>
            {
                // The read reaches a replacement; the endpoint is put back before the decision.
                await using AppDbContext edit = CreateContext();
                Printer printer = await edit.Printers.SingleAsync(p => p.Id == id);
                string original = printer.ServerUrl;
                printer.ServerUrl = "http://replacement-printer.local";
                await edit.SaveChangesAsync();
                printer.ServerUrl = original;
                await edit.SaveChangesAsync();
                return Printing("PUG_v4_part.gcode") with { Id = id };
            });
        var sut = new DispatchRecoveryService(
            CreateContext(), new DbOutboxSequenceAllocator(), Options.Create(new DispatchEscalationOptions()), _clock,
            NullLogger<DispatchRecoveryService>.Instance, printers.Object, CachedStatus(null));

        DispatchRecoveryResult result = await ConfirmStartedAsync(sut, fixture, "confirm-flap");

        result.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        JsonError(result).Should().Be(DispatchRecoveryService.TransitionRejectedPrinterChanged);
        await AssertClaimUnchangedAsync(fixture);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task GetReconciliationAsync_AdHocStartWithoutQueuedJob_DoesNotOfferConfirmation()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        await using (AppDbContext seed = CreateContext())
        {
            (await seed.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId)).PrintJobId = null;
            (await seed.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId)).ActiveJobId = null;
            await seed.SaveChangesAsync();
        }

        await AssertNotOfferedAsync(fixture, Printing("PUG_v4_part.gcode"));
    }

    private async Task AssertNotOfferedAsync(RecoveryFixture fixture, PrinterStatusDto live)
    {
        DispatchRecoveryResult offer = await CreateRecoveryService(CreateContext(), live)
            .GetReconciliationAsync(fixture.PrinterId, recoveryPermission: true, CancellationToken.None);
        using JsonDocument body = JsonDocument.Parse(offer.BodyJson);
        body.RootElement.GetProperty("hasIndeterminateClaim").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("printingMatchFileName").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private async Task AssertClaimUnchangedAsync(RecoveryFixture fixture)
    {
        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync(a => a.Id == fixture.AttemptId);
        attempt.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
        attempt.RequiresReconciliation.Should().BeTrue();
        (await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Starting);
        (await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId)).PhysicalControlCommandId
            .Should().Be(fixture.AttemptId, "the start fence must stay in place");
    }
    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_SameIdempotencyKey_ReplaysTheDecision()
    {
        RecoveryFixture fixture = await SeedIndeterminateClaimAsync(senderSettled: true);
        PrinterStatusDto live = Printing("PUG_v4_part.gcode");

        DispatchRecoveryResult first = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), live), fixture, "confirm-replay");
        DispatchRecoveryResult replay = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), null), fixture, "confirm-replay");

        replay.StatusCode.Should().Be(first.StatusCode).And.Be(StatusCodes.Status200OK);
        replay.BodyJson.Should().Be(first.BodyJson);
        await using AppDbContext verify = CreateContext();
        (await verify.DispatchRecoveryJournalEntries.CountAsync()).Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConfirmStartedAsync_NoStartBarrier_ReturnsTheSavedRevisionAsETag()
    {
        RecoveryFixture seeded = await SeedIndeterminateClaimAsync(senderSettled: true);
        long stateRevision;
        await using (AppDbContext seed = CreateContext())
        {
            // An unknown outcome can be recorded without a start barrier on the printer.
            PrinterDispatchState unbarred = await seed.PrinterDispatchStates.SingleAsync(s => s.PrinterId == seeded.PrinterId);
            unbarred.PhysicalControlCommandId = null;
            unbarred.PhysicalControlAttemptId = null;
            unbarred.PhysicalControlOperation = null;
            unbarred.PhysicalControlActorSubject = null;
            unbarred.PhysicalControlStartedAtUtc = null;
            unbarred.PhysicalControlRequiresReconciliation = false;
            await seed.SaveChangesAsync();
            stateRevision = unbarred.Revision;
        }
        RecoveryFixture fixture = seeded with { StateRevision = stateRevision };
        PrinterStatusDto live = Printing("PUG_v4_part.gcode");

        DispatchRecoveryResult first = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), live), fixture, "confirm-unbarred");
        DispatchRecoveryResult replay = await ConfirmStartedAsync(CreateRecoveryService(CreateContext(), null), fixture, "confirm-unbarred");

        first.StatusCode.Should().Be(StatusCodes.Status200OK);
        await using AppDbContext verify = CreateContext();
        PrinterDispatchState saved = await verify.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == fixture.PrinterId);
        saved.Revision.Should().Be(stateRevision + 1);
        first.ETag.Should().Be(RevisionETag.EncodeQuoted(saved.Revision));
        replay.ETag.Should().Be(first.ETag);
    }

    [Fact]
    public void Validate_NonIncreasingThresholds_ReturnsFailure()
    {
        DispatchEscalationOptionsValidator validator = new();

        validator.Validate(null, new DispatchEscalationOptions
        {
            OperationalAfter = TimeSpan.FromMinutes(5),
            CriticalAfter = TimeSpan.FromMinutes(5),
            HardLimitAfter = TimeSpan.FromHours(1),
        }).Failed.Should().BeTrue();
        validator.Validate(null, new DispatchEscalationOptions
        {
            OperationalAfter = TimeSpan.FromMinutes(5),
            CriticalAfter = TimeSpan.FromMinutes(10),
            HardLimitAfter = TimeSpan.FromMinutes(10),
        }).Failed.Should().BeTrue();
    }

    private static Task<DispatchRecoveryResult> RecoverAsync(
        DispatchRecoveryService sut,
        RecoveryFixture fixture,
        string idempotencyKey,
        DispatchRecoveryRequest request) =>
        sut.RecoverAsync(
            fixture.PrinterId,
            "operator-1",
            fixture.StateRevision,
            RevisionETag.EncodeQuoted(fixture.StateRevision),
            idempotencyKey,
            request,
            null,
            CancellationToken.None);

    private static Task<DispatchRecoveryResult> ConfirmStartedAsync(
        DispatchRecoveryService sut,
        RecoveryFixture fixture,
        string idempotencyKey) =>
        sut.ConfirmStartedAsync(
            fixture.PrinterId,
            "operator-1",
            fixture.StateRevision,
            idempotencyKey,
            new DispatchConfirmStartedRequest { DispatchAttemptId = fixture.AttemptId, ClaimRevision = fixture.AttemptRevision },
            null,
            CancellationToken.None);

    private async Task<RecoveryFixture> SeedIndeterminateClaimAsync(
        bool senderSettled,
        LiveSenderKind liveSenderKind = LiveSenderKind.None,
        DateTime? claimedAtUtc = null,
        int copies = 1,
        QueueOutboxEventStatus? observationStatus = null)
    {
        await using AppDbContext db = CreateContext();
        await db.Database.EnsureCreatedAsync();
        await using Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction = await db.Database.BeginTransactionAsync();
        var sequenceAllocator = new DbOutboxSequenceAllocator();
        DateTime now = _clock.GetUtcNow().UtcDateTime;
        Guid printerId = Guid.NewGuid();
        Guid jobId = Guid.NewGuid();
        Guid attemptId = Guid.NewGuid();
        Guid startOutboxId = Guid.NewGuid();
        Guid controlOutboxId = Guid.NewGuid();
        Guid bedClearRecordId = Guid.NewGuid();
        Guid manufacturerId = Guid.NewGuid();
        Guid modelId = Guid.NewGuid();

        db.Manufacturers.Add(new Manufacturer { Id = manufacturerId, Name = $"Test Manufacturer {manufacturerId:N}" });
        db.PrinterModels.Add(new PrinterModel { Id = modelId, ManufacturerId = manufacturerId, Name = $"Test Model {modelId:N}" });
        var printer = new Printer
        {
            Id = printerId,
            Name = "Recovery Printer",
            ServerUrl = $"http://printer-{printerId:N}.local",
            ManufacturerId = manufacturerId,
            ModelId = modelId,
            IsEnabled = true,
            IsAvailable = true,
            BackendPort = 7125,
            ConfigurationRevision = 1,
        };
        db.Printers.Add(printer);
        db.PrinterDispatchStates.Add(new PrinterDispatchState
        {
            PrinterId = printerId,
            ActiveJobId = jobId,
            ActiveDispatchAttemptId = attemptId,
            PhysicalControlCommandId = attemptId,
            PhysicalControlAttemptId = attemptId,
            PhysicalControlOperation = "start",
            PhysicalControlActorSubject = "operator-1",
            PhysicalControlStartedAtUtc = now,
            PhysicalControlRequiresReconciliation = true,
            QueueRevision = 1,
        });
        db.PrintJobs.Add(new PrintJob
        {
            Id = jobId,
            Name = "Recovery job",
            Copies = copies,
            AssignedPrinterId = printerId,
            Status = PrintJobStatus.Starting,
            QueuePosition = 1,
            Priority = (int)PrintJobPriority.Normal,
            CreatedAt = now,
            UpdatedAt = now,
            QueuedAt = now,
            ActualStartTime = now,
        });
        db.QueueDispatchAttempts.Add(new QueueDispatchAttempt
        {
            Id = attemptId,
            PrintJobId = jobId,
            PrinterId = printerId,
            PrinterConfigRevision = 1,
            PrinterEndpointHashAtClaim = ControlPrinterSnapshot.FromPrinter(printer).EndpointHash,
            AttemptNumber = 1,
            ActorSubject = "operator-1",
            StartPathKind = "Manual",
            ClaimedAtUtc = claimedAtUtc ?? now.AddMinutes(-30),
            Outcome = DispatchAttemptOutcome.Unknown,
            IsRetryable = true,
            RequiresReconciliation = true,
            BackendCallPhase = DispatchBackendCallPhase.AwaitingReconciliation,
            BackendCallStartedAtUtc = now.AddMinutes(-31),
            BackendResponseAtUtc = now.AddMinutes(-30),
            BackendSenderSettledAtUtc = senderSettled ? now.AddMinutes(-30) : null,
            ErrorCode = "backend_outcome_unknown",
            ErrorDetail = "response lost",
            BackendFileName = ConfirmFileName,
            UpdatedAtUtc = now,
        });
        db.QueueDispatchOutbox.Add(new QueueDispatchOutbox
        {
            Id = startOutboxId,
            Sequence = await sequenceAllocator.AllocateAsync(db),
            AggregateType = nameof(PrintJob),
            AggregateId = jobId,
            PrinterId = printerId,
            AttemptId = attemptId,
            EventType = BedClearAcknowledgementService.BackendStartCommandEventType,
            PayloadJson = "{}",
            Status = liveSenderKind == LiveSenderKind.StartProcessing ? QueueOutboxEventStatus.Processing : QueueOutboxEventStatus.Pending,
            FailureCode = liveSenderKind == LiveSenderKind.StartProcessing ? null : "backend_outcome_unknown",
            CreatedAtUtc = now,
        });
        db.QueueDispatchOutbox.Add(new QueueDispatchOutbox
        {
            Id = controlOutboxId,
            Sequence = await sequenceAllocator.AllocateAsync(db),
            AggregateType = nameof(PrintJob),
            AggregateId = jobId,
            PrinterId = printerId,
            AttemptId = attemptId,
            EventType = observationStatus.HasValue
                ? BackendControlCommandConsumerService.ObservationEventType
                : BackendControlCommandConsumerService.EventType,
            PayloadJson = observationStatus.HasValue
                ? JsonSerializer.Serialize(new BackendControlCommandConsumerService.BackendControlPayload(
                    jobId, printerId, attemptId, null, null, null, "cancel", "operator-1"))
                : "{}",
            Status = observationStatus ?? (liveSenderKind == LiveSenderKind.ControlProcessing
                ? QueueOutboxEventStatus.Processing : QueueOutboxEventStatus.Pending),
            LastAttemptedAtUtc = observationStatus.HasValue ? now.AddMinutes(-10) : null,
            CreatedAtUtc = observationStatus.HasValue ? now.AddMinutes(-10) : now,
        });
        db.BedClearCommandRecords.Add(new BedClearCommandRecord
        {
            Id = bedClearRecordId,
            PrinterId = printerId,
            JobId = jobId,
            IdempotencyKey = $"ack-{Guid.NewGuid():N}",
            RequestSha256 = new string('a', 64),
            ActorSubject = "operator-1",
            Status = BedClearCommandStatus.Pending,
            OutboxEventId = startOutboxId,
            DispatchAttemptId = attemptId,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
            ExpiresAtUtc = now.AddMinutes(15),
        });

        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        PrinterDispatchState state = await db.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == printerId);
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == attemptId);
        return new RecoveryFixture(
            printerId,
            jobId,
            attemptId,
            state.Revision,
            attempt.Revision,
            startOutboxId,
            controlOutboxId,
            bedClearRecordId);
    }

    private AppDbContext CreateContext()
    {
        DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString, sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"))
            .Options;
        var ctx = new AppDbContext(options);
        ctx.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF;");
        return ctx;
    }

    private ServiceProvider CreateServiceProvider() =>
        new ServiceCollection()
            .AddDbContext<AppDbContext>(builder => builder.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .BuildServiceProvider();

    private DispatchRecoveryService CreateRecoveryService(AppDbContext db, PrinterStatusDto? liveStatus = null) =>
        new(
            db,
            new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()),
            _clock,
            NullLogger<DispatchRecoveryService>.Instance,
            LiveStatus(liveStatus),
            CachedStatus(liveStatus));

    private static IPrintersService LiveStatus(PrinterStatusDto? status)
    {
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.GetStatusDtoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid id, CancellationToken _) => (status ?? new PrinterStatusDto(id, false, null, null)) with { Id = id });
        return printers.Object;
    }

    private static IPrinterStatusCacheReader CachedStatus(PrinterStatusDto? status)
    {
        var cache = new Mock<IPrinterStatusCacheReader>();
        cache.Setup(c => c.GetStatus(It.IsAny<Guid>())).Returns((Guid id) => status is null ? null : status with { Id = id });
        return cache.Object;
    }

    private static PrinterStatusDto Printing(string fileName, string state = "printing") =>
        new(Guid.Empty, true, state, 42) { FileName = fileName };

    private static DispatchClaimService CreateClaim(AppDbContext db) =>
        new(
            db,
            DispatchTestDoubles.OnlineIdleReader(Guid.Empty),
            new DbOutboxSequenceAllocator(),
            NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

    private static string JsonError(DispatchRecoveryResult result)
    {
        using JsonDocument body = JsonDocument.Parse(result.BodyJson);
        return body.RootElement.GetProperty("error").GetString()!;
    }

    private sealed record RecoveryFixture(
        Guid PrinterId,
        Guid JobId,
        Guid AttemptId,
        long StateRevision,
        long AttemptRevision,
        Guid StartOutboxId,
        Guid ControlOutboxId,
        Guid BedClearRecordId);

    public enum LiveSenderKind
    {
        None,
        StartProcessing,
        ControlProcessing,
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

/// <summary>Header and authorization guard coverage for dispatch recovery endpoints.</summary>
public sealed class DispatchRecoveryControllerTests
{
    [Fact]
    public async Task RecoverAsync_MissingIfMatch_ReturnsPreconditionRequiredBeforeServiceCall()
    {
        Guid printerId = Guid.NewGuid();
        var recovery = new Mock<IDispatchRecoveryService>(MockBehavior.Strict);
        var authorization = AuthorizedPrinter(printerId, canAccess: true);
        DispatchRecoveryController controller = CreateController(recovery.Object, authorization.Object);
        controller.Request.Headers["Idempotency-Key"] = "recover";

        IActionResult action = await controller.RecoverAsync(
            printerId,
            new DispatchRecoveryRequest(),
            "recover",
            CancellationToken.None);

        ObjectResult result = action.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        ErrorCode(result).Should().Be("precondition_required");
        recovery.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RecoverAsync_InvalidIfMatch_ReturnsBadRequestBeforeServiceCall()
    {
        Guid printerId = Guid.NewGuid();
        var recovery = new Mock<IDispatchRecoveryService>(MockBehavior.Strict);
        var authorization = AuthorizedPrinter(printerId, canAccess: true);
        DispatchRecoveryController controller = CreateController(recovery.Object, authorization.Object);
        controller.Request.Headers.IfMatch = "not-base64";
        controller.Request.Headers["Idempotency-Key"] = "recover";

        IActionResult action = await controller.RecoverAsync(
            printerId,
            new DispatchRecoveryRequest(),
            "recover",
            CancellationToken.None);

        BadRequestObjectResult result = action.Should().BeOfType<BadRequestObjectResult>().Subject;
        ErrorCode(result).Should().Be("invalid_if_match");
        recovery.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RecoverAsync_MissingIdempotencyKey_ReturnsPreconditionRequiredBeforeServiceCall()
    {
        Guid printerId = Guid.NewGuid();
        var recovery = new Mock<IDispatchRecoveryService>(MockBehavior.Strict);
        var authorization = AuthorizedPrinter(printerId, canAccess: true);
        DispatchRecoveryController controller = CreateController(recovery.Object, authorization.Object);
        controller.Request.Headers.IfMatch = RevisionETag.EncodeQuoted(1);

        IActionResult action = await controller.RecoverAsync(
            printerId,
            new DispatchRecoveryRequest(),
            null,
            CancellationToken.None);

        ObjectResult result = action.Should().BeOfType<ObjectResult>().Subject;
        result.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        ErrorCode(result).Should().Be("idempotency_key_required");
        recovery.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RecoverAsync_OutOfScopePrinter_ReturnsNotFoundBeforeHeaderValidation()
    {
        Guid printerId = Guid.NewGuid();
        var recovery = new Mock<IDispatchRecoveryService>(MockBehavior.Strict);
        var authorization = AuthorizedPrinter(printerId, canAccess: false);
        DispatchRecoveryController controller = CreateController(recovery.Object, authorization.Object);

        IActionResult action = await controller.RecoverAsync(
            printerId,
            new DispatchRecoveryRequest(),
            null,
            CancellationToken.None);

        NotFoundObjectResult result = action.Should().BeOfType<NotFoundObjectResult>().Subject;
        ErrorCode(result).Should().Be("printer_not_found");
        recovery.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ConfirmStartedAsync_OutOfScopeOrMissingHeaders_NeverReachesTheService()
    {
        Guid printerId = Guid.NewGuid();
        var recovery = new Mock<IDispatchRecoveryService>(MockBehavior.Strict);

        IActionResult outOfScope = await CreateController(recovery.Object, AuthorizedPrinter(printerId, canAccess: false).Object)
            .ConfirmStartedAsync(printerId, new DispatchConfirmStartedRequest(), "key", CancellationToken.None);
        DispatchRecoveryController inScope = CreateController(recovery.Object, AuthorizedPrinter(printerId, canAccess: true).Object);
        IActionResult noIfMatch = await inScope.ConfirmStartedAsync(printerId, new DispatchConfirmStartedRequest(), "key", CancellationToken.None);

        ErrorCode(outOfScope.Should().BeOfType<NotFoundObjectResult>().Subject).Should().Be("printer_not_found");
        noIfMatch.Should().BeOfType<ObjectResult>().Which.StatusCode.Should().Be(StatusCodes.Status428PreconditionRequired);
        recovery.VerifyNoOtherCalls();
    }

    private static Mock<IQueueResourceAuthorizationService> AuthorizedPrinter(Guid printerId, bool canAccess)
    {
        var authorization = new Mock<IQueueResourceAuthorizationService>(MockBehavior.Strict);
        authorization.Setup(service => service.CanAccessPrinterAsync(
                It.IsAny<ClaimsPrincipal>(),
                printerId,
                PrinterGroupAccessLevel.Manage,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(canAccess);
        return authorization;
    }

    private static DispatchRecoveryController CreateController(
        IDispatchRecoveryService recovery,
        IQueueResourceAuthorizationService authorization)
    {
        ClaimsIdentity identity = new(
        [
            new Claim(ClaimTypes.NameIdentifier, "operator-1"),
            new Claim("sub", "operator-1"),
        ], "test");
        return new DispatchRecoveryController(recovery, authorization)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) },
            },
        };
    }

    private static string ErrorCode(ObjectResult result) =>
        result.Value!.GetType().GetProperty("error")!.GetValue(result.Value) as string ?? string.Empty;
}
