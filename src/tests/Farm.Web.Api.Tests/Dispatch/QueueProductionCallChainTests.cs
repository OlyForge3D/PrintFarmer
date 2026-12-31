// <copyright file="QueueProductionCallChainTests.cs" company="OlyForge3D">
// Copyright (c) OlyForge3D. All rights reserved.
// </copyright>

using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Farm.Backend.Plugin.Moonraker;
using Farm.Backend.Plugin.OctoPrint;
using Farm.Backend.Plugin.PrusaLink;
using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.Attention;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Repositories.Attention;
using Farm.Infrastructure.Repositories.Printers;
using Farm.Infrastructure.Repositories.Queue;
using Farm.Infrastructure.Repositories.UnitOfWork;
using Farm.Infrastructure.Services;
using Farm.Infrastructure.Services.Attention;
using Farm.Infrastructure.Services.Attention.Sources;
using Farm.Infrastructure.Services.AutoDispatch;
using Farm.Infrastructure.Services.AutoTagging;
using Farm.Infrastructure.Services.Cost;
using Farm.Infrastructure.Services.Diagnostics;
using Farm.Infrastructure.Services.FailureDetection;
using Farm.Infrastructure.Services.FileManagement;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Maintenance;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using Farm.Infrastructure.Services.SignalR;
using Farm.Infrastructure.Services.Spoolman;
using Farm.Infrastructure.Services.Statistics;
using Farm.Infrastructure.Services.StorageManagement;
using Farm.Infrastructure.Settings;
using Farm.Infrastructure.Telemetry;
using Farm.Infrastructure.Tests.Dispatch;
using Farm.Modules.PrintQueue.Controllers;
using Farm.Modules.PrintQueue.Controllers.Requests;
using Farm.Modules.PrintQueue.Services.PrintQueue;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Npgsql;

namespace Farm.Web.Api.Tests.Dispatch;

/// <summary>
/// Production call-chain matrix for the calibration queue/dispatch feature (issue #900,
/// defect 15).
///
/// These tests drive the real production services against migrated SQLite, PostgreSQL or SQL Server
/// databases — no enum reflection, no metadata assertions, no direct-field pokes standing in
/// for behaviour. Coverage:
/// <list type="bullet">
///   <item>all start paths (queue claim, ad-hoc claim) and their guards;</item>
///   <item>concurrent queue create against the filtered unique index;</item>
///   <item>durable command consumer outcome semantics;</item>
///   <item>reconciler classification of an unmatched printing backend;</item>
///   <item>terminal cleanup releasing leases and acknowledgements;</item>
///   <item>the hard filament gate;</item>
///   <item>event isolation, gap detection and de-duplication;</item>
///   <item>ETag-guarded mutations and acknowledgement invalidation drift;</item>
///   <item>audit rows and payload redaction.</item>
/// </list>
/// </summary>
public sealed class QueueProductionCallChainTests : IAsyncDisposable
{
    private const int SpoolId = 7777;
    private const string Material = "PLA";
    private static readonly Guid CalibrationOwnerId = Guid.NewGuid();
    private static readonly BackendTimeoutSettings DefaultBackendTimeoutValues = new();
    private static readonly IOptions<BackendTimeoutSettings> DefaultBackendTimeoutSettings =
        Options.Create(DefaultBackendTimeoutValues);
    private static readonly byte[] AuthoritativeGcodeBytes =
        Encoding.UTF8.GetBytes("G28\nG1 X10 Y10\n");
    private static readonly string AuthoritativeGcodeSha256 =
        Convert.ToHexString(SHA256.HashData(AuthoritativeGcodeBytes))
            .ToLowerInvariant();

    private readonly SqliteConnection _keepAlive;
    private readonly string _connectionString;

    public QueueProductionCallChainTests()
    {
        _connectionString = $"Data Source=file:pfarm_prod_{Guid.NewGuid():N}?mode=memory&cache=shared;Foreign Keys=False";
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
    }

    public async ValueTask DisposeAsync()
    {
        await _keepAlive.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogPinnedDispatch_VerifiesTheExactUploadStreamBeforeAnySend(bool sameSizeCorruption)
    {
        string storageRoot = Path.Join(AppContext.BaseDirectory, $"catalog-pin-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            await using AppDbContext db = CreateContext();
            Fixture fixture = await SeedStandardJobAsync(db);
            PrintJob job = await db.PrintJobs.SingleAsync(x => x.Id == fixture.JobId);
            GcodeFile file = await db.GcodeFiles.SingleAsync(x => x.Id == fixture.GcodeId);
            file.CalibrationAttemptId = null;
            file.CalibrationOrchestrationId = null;
            file.CalibrationProjectId = null;
            file.CalibrationManifestSha256 = null;
            file.SourceArtifactId = null;
            file.SourceSliceJobId = null;
            file.ContentSha256 = null;
            file.IsImmutable = false;
            file.PromotedAtUtc = null;
            job.GcodeContentSha256 = AuthoritativeGcodeSha256;
            job.PinnedGcodeFileSizeBytes = AuthoritativeGcodeBytes.Length;
            await db.SaveChangesAsync();
            string etag = Convert.ToBase64String(job.RowVersion!);
            byte[] corrupt = sameSizeCorruption
                ? Enumerable.Repeat((byte)'X', AuthoritativeGcodeBytes.Length).ToArray()
                : "M112\n"u8.ToArray();
            await File.WriteAllBytesAsync(Path.Join(storageRoot, "gcode", file.FileName), corrupt);
            var printers = new Mock<IPrintersService>();
            var storage = new Mock<IStoragePathService>();
            storage.Setup(x => x.GetGcodeStorageDirectory()).Returns(storageRoot);
            PrintJobManagementService management = CreateManagementService(db, printers.Object, storage.Object,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            JobQueueController controller = CreateJobQueueController(management,
                Mock.Of<IBedClearAcknowledgementService>(), db);
            controller.Request.Headers.IfMatch = $"\"{etag}\"";
            IActionResult response = await controller.DispatchJobAsync(fixture.JobId);
            QueuedPrintJobDto result = Assert.IsType<QueuedPrintJobDto>(Assert.IsAssignableFrom<ObjectResult>(response).Value);
            result.DispatchResult!.ErrorCode.Should().Be(sameSizeCorruption ? "gcode_byte_hash_mismatch" : "gcode_size_mismatch");
            printers.Verify(x => x.UploadAndStartPrintAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()), Times.Never);
            db.ChangeTracker.Clear();
            PrintJob saved = await db.PrintJobs.SingleAsync(x => x.Id == fixture.JobId);
            saved.Status.Should().NotBe(PrintJobStatus.Printing);
            saved.GcodeContentSha256.Should().Be(AuthoritativeGcodeSha256);
            saved.PinnedGcodeFileSizeBytes.Should().Be(AuthoritativeGcodeBytes.Length);
        }
        finally
        {
            Directory.Delete(storageRoot, recursive: true);
        }
    }

    // =========================================================================
    // Start paths
    // =========================================================================

    [Fact]
    public void ActorIdentity_InvalidNameIdentifierFallsBackToGuidSubject()
    {
        Guid userId = Guid.NewGuid();
        var principal = new System.Security.Claims.ClaimsPrincipal(
            new System.Security.Claims.ClaimsIdentity(
            [
                new System.Security.Claims.Claim(
                    System.Security.Claims.ClaimTypes.NameIdentifier,
                    "display-name"),
                new System.Security.Claims.Claim("sub", userId.ToString()),
            ],
            "test"));

        QueueActorIdentity.Resolve(principal).Should().Be(userId.ToString());
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_QueueClaim_WritesAttemptHistoryAuditAndOutbox_InOneTransaction()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimService claim = CreateClaim(ctx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));

        DispatchClaimResult result = await claim.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeTrue(result.ErrorDetail);

        await using AppDbContext verify = CreateContext();

        PrintJob job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Starting, "the claim is the only writer of Starting");

        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts
            .SingleAsync(a => a.PrintJobId == fixture.JobId);
        attempt.BackendCommandId.Should().NotBeNullOrWhiteSpace(
            "backend identity must be persisted BEFORE any network I/O so an unknown outcome is reconcilable");

        (await verify.JobStateHistories.CountAsync(h => h.JobId == fixture.JobId)).Should().Be(
            1, "the claim transaction must write job state history");

        QueueOperationAudit audit = await verify.QueueOperationAudits
            .SingleAsync(a => a.PrintJobId == fixture.JobId && a.Operation == QueueAuditOperations.DispatchClaim);
        audit.Outcome.Should().Be(QueueAuditOutcomes.Success);
        audit.ActorSubject.Should().Be("operator-1");

        (await verify.QueueDispatchOutbox.CountAsync(e =>
            e.AggregateId == fixture.JobId &&
            e.EventType == "PrintFarmer.Queue.JobDispatchStarted.v1")).Should().Be(1);
        (await verify.QueueDispatchOutbox.CountAsync(e =>
            e.AggregateId == fixture.JobId &&
            e.EventType == QueueLifecycleEventWriter.EventTypeBedClearConsumed)).Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_FilamentOverride_ClaimsExactMismatchAndWritesDurableAudit()
    {
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedStandardJobAsync(seed);
            PrintJob job = await seed.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
            job.RequiredMaterialType = "PETG";
            job.EstimatedFilamentUsage = 100;
            Printer printer = await seed.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            printer.CurrentMaterial = "PLA";
            // Load spool 42 on the fixture's primary toolhead (the loaded-spool source of truth).
            foreach (Toolhead toolhead in await seed.Toolheads
                .Where(candidate => candidate.PrinterId == fixture.PrinterId)
                .ToListAsync())
            {
                toolhead.CurrentSpoolId = 42;
            }
            await seed.SaveChangesAsync();
        }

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
                    500,
                    null,
                    false));
        await using (AppDbContext claimContext = CreateContext())
        {
            PrintJob reviewedJob = await claimContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Printer reviewedPrinter = await claimContext.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            FilamentCheckResult reviewedCheck =
                await FilamentPreflightEvaluator.CheckAsync(
                    reviewedPrinter,
                    await claimContext.Toolheads.AsNoTracking()
                        .Where(candidate => candidate.PrinterId == fixture.PrinterId).ToListAsync(),
                    reviewedJob,
                    spoolResolver: null,
                    spoolmanService.Object,
                    NullLogger.Instance,
                    CancellationToken.None);
            var authorization = new FilamentOverrideAuthorization(
                reviewedCheck.Outcome.ToString(),
                reviewedCheck.Message!,
                reviewedCheck.LoadedMaterial,
                reviewedCheck.RequiredMaterial,
                reviewedCheck.RemainingWeightG,
                reviewedCheck.RequiredWeightG,
                FilamentPreflightEvaluator.ComputeVersion(reviewedCheck),
                reviewedPrinter.RowVersion!,
                OverrideApproved: true);
            DispatchClaimResult accepted = await CreateClaim(
                    claimContext,
                    DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                .AcquireClaimAsync(new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "FilamentOverride",
                    null,
                    null,
                    null,
                    authorization));
            accepted.Success.Should().BeTrue(accepted.ErrorDetail);
        }

        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId))
            .Status.Should().Be(PrintJobStatus.Starting);
        QueueOperationAudit audit = await verify.QueueOperationAudits.SingleAsync(
            candidate =>
                candidate.PrintJobId == fixture.JobId &&
                candidate.Operation == QueueAuditOperations.SafetyOverride);
        audit.ActorSubject.Should().Be("operator-1");
        audit.ReasonCode.Should().Be("filament_override");
        audit.DetailJson.Should().Contain("Material mismatch: loaded PLA, job requires PETG");
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartPath_StandardJob_SpoolOrMaterialStateNeverBlocksManualClaim(bool mismatchedSpoolLoaded)
    {
        // Issue #3947: with no spool on the toolhead (and a stale job spool id), or with a
        // known material mismatch, a manual start proceeds; filament tracking is simply off.
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedStandardJobAsync(seed);
            PrintJob job = await seed.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
            job.RequiredMaterialType = "PETG";
            job.EstimatedFilamentUsage = 100;
            job.SpoolmanSpoolId = 99;
            foreach (Toolhead toolhead in await seed.Toolheads
                .Where(candidate => candidate.PrinterId == fixture.PrinterId)
                .ToListAsync())
            {
                toolhead.CurrentSpoolId = mismatchedSpoolLoaded ? 42 : null;
                toolhead.CurrentMaterial = mismatchedSpoolLoaded ? "PLA" : null;
            }
            await seed.SaveChangesAsync();
        }

        await using (AppDbContext claimContext = CreateContext())
        {
            DispatchClaimResult result = await CreateClaim(
                    claimContext,
                    DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                .AcquireClaimAsync(new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    null,
                    null,
                    null));
            result.Success.Should().BeTrue(result.ErrorDetail);
        }

        await using AppDbContext verify = CreateContext();
        PrintJob claimed = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        claimed.Status.Should().Be(PrintJobStatus.Starting);
        claimed.BlockedReasonCode.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_StandardJob_WhenFilamentEvidenceChangesAtClaimTime_StillClaims()
    {
        // Issue #3947: filament evidence is advisory for standard jobs, so changed evidence
        // between review and claim is not a claim fence.
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedStandardJobAsync(seed);
            PrintJob job = await seed.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
            job.RequiredMaterialType = "PETG";
            job.EstimatedFilamentUsage = 100;
            // Load spool 42 on the fixture's primary toolhead (the loaded-spool source of truth).
            foreach (Toolhead toolhead in await seed.Toolheads
                .Where(candidate => candidate.PrinterId == fixture.PrinterId)
                .ToListAsync())
            {
                toolhead.CurrentSpoolId = 42;
            }
            await seed.SaveChangesAsync();
        }

        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .SetupSequence(service => service.GetSpoolByIdAsync(
                42,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new SpoolmanSpoolDto(
                    42,
                    "PLA spool",
                    "PLA",
                    500,
                    null,
                    false))
            .ReturnsAsync(
                new SpoolmanSpoolDto(
                    42,
                    "ABS spool",
                    "ABS",
                    500,
                    null,
                    false));
        await using AppDbContext claimContext = CreateContext();
        PrintJob reviewedJob = await claimContext.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        Printer reviewedPrinter = await claimContext.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        FilamentCheckResult reviewedCheck =
            await FilamentPreflightEvaluator.CheckAsync(
                reviewedPrinter,
                await claimContext.Toolheads.AsNoTracking()
                    .Where(candidate => candidate.PrinterId == fixture.PrinterId).ToListAsync(),
                reviewedJob,
                spoolResolver: null,
                spoolmanService.Object,
                NullLogger.Instance,
                CancellationToken.None);
        var authorization = new FilamentOverrideAuthorization(
            reviewedCheck.Outcome.ToString(),
            reviewedCheck.Message!,
            reviewedCheck.LoadedMaterial,
            reviewedCheck.RequiredMaterial,
            reviewedCheck.RemainingWeightG,
            reviewedCheck.RequiredWeightG,
            FilamentPreflightEvaluator.ComputeVersion(reviewedCheck),
            reviewedPrinter.RowVersion!,
            OverrideApproved: true);

        DispatchClaimResult result = await CreateClaim(
                claimContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "FilamentOverride",
                null,
                null,
                null,
                authorization));

        result.Success.Should().BeTrue(result.ErrorDetail);
        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId))
            .Status.Should().Be(PrintJobStatus.Starting);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_StandardJob_WhenSpoolAssignmentChangesAfterReview_StillClaims()
    {
        // Issue #3947: a stale reviewed printer revision / filament check version from a spool
        // swap does not stop a standard (auto-dispatch) claim.
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedStandardJobAsync(seed);
            PrintJob job = await seed.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
            job.RequiredMaterialType = "PLA";
            job.EstimatedFilamentUsage = 100;
            // Load spool 42 on the fixture's primary toolhead (the loaded-spool source of truth).
            foreach (Toolhead toolhead in await seed.Toolheads
                .Where(candidate => candidate.PrinterId == fixture.PrinterId)
                .ToListAsync())
            {
                toolhead.CurrentSpoolId = 42;
            }
            await seed.SaveChangesAsync();
        }

        Mock<ISpoolmanService> spoolmanService = new();
        spoolmanService
            .Setup(service => service.GetSpoolByIdAsync(
                It.IsAny<int>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
                new SpoolmanSpoolDto(
                    42,
                    "PLA spool",
                    "PLA",
                    500,
                    null,
                    false));
        FilamentOverrideAuthorization authorization;
        await using (AppDbContext reviewContext = CreateContext())
        {
            PrintJob reviewedJob = await reviewContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Printer reviewedPrinter = await reviewContext.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            FilamentCheckResult reviewedCheck =
                await FilamentPreflightEvaluator.CheckAsync(
                    reviewedPrinter,
                    await reviewContext.Toolheads.AsNoTracking()
                        .Where(candidate => candidate.PrinterId == fixture.PrinterId).ToListAsync(),
                    reviewedJob,
                    spoolResolver: null,
                    spoolmanService.Object,
                    NullLogger.Instance,
                    CancellationToken.None);
            authorization = new FilamentOverrideAuthorization(
                reviewedCheck.Outcome.ToString(),
                reviewedCheck.Message ?? "Filament compatible.",
                reviewedCheck.LoadedMaterial,
                reviewedCheck.RequiredMaterial,
                reviewedCheck.RemainingWeightG,
                reviewedCheck.RequiredWeightG,
                FilamentPreflightEvaluator.ComputeVersion(reviewedCheck),
                reviewedPrinter.RowVersion!,
                OverrideApproved: false);
        }

        await using (AppDbContext concurrentContext = CreateContext())
        {
            await SetPrimaryToolheadSpoolAsync(concurrentContext, fixture.PrinterId, 43);
            await concurrentContext.SaveChangesAsync();
        }

        await using AppDbContext claimContext = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                claimContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "system:auto-dispatch",
                "AutoDispatch",
                null,
                null,
                null,
                authorization));

        result.Success.Should().BeTrue(result.ErrorDetail);
        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId))
            .Status.Should().Be(PrintJobStatus.Starting);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_CalibrationJob_WhenReviewedFilamentEvidenceIsStale_IsNotRejectedForFilament()
    {
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(
                seed,
                withAck: true,
                jobKind: JobKind.FilamentCalibration);
        }

        await using AppDbContext claimContext = CreateContext();
        Printer printer = await claimContext.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        var staleAuthorization = new FilamentOverrideAuthorization(
            FilamentCheckOutcome.Compatible.ToString(),
            "Filament is compatible.",
            "PLA",
            "PLA",
            null,
            null,
            new byte[32],
            printer.RowVersion!,
            OverrideApproved: false);

        DispatchClaimResult result = await CreateClaim(
                claimContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "FilamentOverride",
                null,
                null,
                null,
                staleAuthorization));

        // Filament evidence is no longer fenced for calibration (#3947); the claim is
        // still refused, but only by non-filament calibration gates.
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().NotBe("filament_check_changed");
        result.CurrentFilamentCheck.Should().BeNull();
        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId))
            .Status.Should().NotBe(PrintJobStatus.Starting);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_AdHocClaim_BlocksASecondConcurrentStartOnTheSamePrinter()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);

        await using AppDbContext ctx1 = CreateContext();
        DispatchClaimResult first = await CreateClaim(ctx1, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "SliceBridge", "a.gcode"));

        first.Success.Should().BeTrue(first.ErrorDetail);

        await using AppDbContext ctx2 = CreateContext();
        DispatchClaimResult second = await CreateClaim(ctx2, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "PrinterFile", "b.gcode"));

        second.Success.Should().BeFalse("a printer with an in-flight attempt must not accept a second start");
        second.ErrorCode.Should().Be("printer_busy_active");

        await using AppDbContext verify = CreateContext();
        (await verify.QueueOperationAudits.CountAsync(a => a.Operation == QueueAuditOperations.AdHocStart))
            .Should().Be(2, "both the granted and the denied ad-hoc start must be audited");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AdHoc_BackendAccepted_RetainsLeaseAndBlocksRepeatedStart()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);

        await using (AppDbContext firstContext = CreateContext())
        {
            DispatchClaimService firstService = CreateClaim(
                firstContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult first = await firstService.AcquireAdHocClaimAsync(
                new AdHocDispatchClaimRequest(
                    fixture.PrinterId,
                    "op",
                    "SliceBridge",
                    "accepted.gcode"));
            first.Success.Should().BeTrue(first.ErrorDetail);
            await firstService.RecordBackendAcceptedAsync(
                first.Attempt!.Id,
                first.Attempt.BackendFileName);
        }

        await using AppDbContext secondContext = CreateContext();
        DispatchClaimResult second = await CreateClaim(
                secondContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(
                fixture.PrinterId,
                "op",
                "SliceBridge",
                "duplicate.gcode"));

        second.Success.Should().BeFalse();
        second.ErrorCode.Should().Be("printer_busy_active");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_ActiveAdHocAttempt_ReturnsPrinterBusy()
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        DispatchClaimResult adHoc = await CreateClaim(
                context,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(
                fixture.PrinterId,
                "operator-1",
                "PrinterFile",
                "external.gcode",
                UseDeterministicFileName: false));
        adHoc.Success.Should().BeTrue(adHoc.ErrorDetail);

        PrintJob job = await context.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState state = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId),
            NullLogger<BedClearAcknowledgementService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "adhoc-busy-ack",
                state.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(BedClearAckOutcome.PrinterBusy);
        (await context.QueueDispatchOutbox.CountAsync(evt =>
            evt.EventType ==
            BedClearAcknowledgementService.BackendStartCommandEventType)).Should().Be(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_CrashBeforeSend_ResumesSameAttemptExactlyOnce()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-resume-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            DispatchClaimResult claim;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(seed, withAck: true);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);

                claim = await CreateClaim(
                        seed,
                        DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                    .AcquireClaimAsync(new DispatchClaimRequest(
                        fixture.JobId,
                        fixture.PrinterId,
                        "operator-1",
                        "BedClear",
                        fixture.AckKey,
                        null,
                        null));
                claim.Success.Should().BeTrue(claim.ErrorDetail);
            }

            var printers = new Mock<IPrintersService>();
            printers.Setup(service => service.UploadAndStartPrintAsync(
                    fixture.PrinterId,
                    claim.Attempt!.BackendFileName!,
                    It.IsAny<Stream>(),
                    It.IsAny<IProgress<UploadAndPrintStage>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(UploadAndPrintResult.Ok("provider-resume-1"));
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);

            await using AppDbContext managementContext = CreateContext();
            DispatchClaimService claimService = CreateClaim(
                managementContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers.Object,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claimService,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator());

            ServiceProvider provider = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
                .AddSingleton<IPrintJobManagementService>(management)
                .BuildServiceProvider();
            await using (provider)
            {
                var consumer = new BackendStartCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendStartCommandConsumerService>.Instance,
                    DefaultBackendTimeoutSettings);
                await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
            }

            printers.Verify(service => service.UploadAndStartPrintAsync(
                fixture.PrinterId,
                claim.Attempt!.BackendFileName!,
                It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            await using AppDbContext verify = CreateContext();
            (await verify.QueueDispatchAttempts.CountAsync(
                attempt => attempt.PrintJobId == fixture.JobId)).Should().Be(1);
            QueueDispatchAttempt persistedAttempt = await verify.QueueDispatchAttempts
                .SingleAsync(attempt => attempt.PrintJobId == fixture.JobId);
            persistedAttempt.Id.Should().Be(claim.Attempt!.Id);
            persistedAttempt.Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
            QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
                evt => evt.EventType ==
                    BedClearAcknowledgementService.BackendStartCommandEventType);
            command.Status.Should().Be(QueueOutboxEventStatus.Published);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_SdcpLostAcknowledgement_RetainsStartFences()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-sdcp-response-loss-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            DispatchClaimResult claim;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(
                    seed,
                    withAck: true,
                    backend: PrinterBackend.SDCP);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
                claim = await CreateClaim(
                        seed,
                        DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                    .AcquireClaimAsync(new DispatchClaimRequest(
                        fixture.JobId,
                        fixture.PrinterId,
                        "operator-1",
                        "BedClear",
                        fixture.AckKey,
                        null,
                        null));
                claim.Success.Should().BeTrue(claim.ErrorDetail);
            }

            var printers = new Mock<IPrintersService>();
            printers.Setup(service => service.UploadAndStartPrintAsync(
                    fixture.PrinterId,
                    claim.Attempt!.BackendFileName!,
                    It.IsAny<Stream>(),
                    It.IsAny<IProgress<UploadAndPrintStage>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(UploadAndPrintResult.Unknown(
                    UploadAndPrintStage.StartingPrint,
                    "SDCP start acknowledgement was lost."));
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            await using AppDbContext managementContext = CreateContext();
            DispatchClaimService claimService = CreateClaim(
                managementContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers.Object,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claimService,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator());
            ServiceProvider provider = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
                .AddSingleton<IPrintJobManagementService>(management)
                .BuildServiceProvider();
            await using (provider)
            {
                var consumer = new BackendStartCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendStartCommandConsumerService>.Instance,
                    DefaultBackendTimeoutSettings);
                await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
            }

            printers.Verify(service => service.UploadAndStartPrintAsync(
                fixture.PrinterId,
                claim.Attempt!.BackendFileName!,
                It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(),
                It.IsAny<CancellationToken>()), Times.Once);
            await AssertIndeterminateFencesAsync(fixture, claim.Attempt!.Id);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_DeadlineAfterCommittedClaim_PreservesClaimAndRetryResumes()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-committed-claim-deadline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(seed, withAck: true);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
            }

            var clock = new ManualTimeProvider();
            bool claimCancellationObserved = false;
            await using AppDbContext managementContext = CreateContext();
            DispatchClaimService realClaim = CreateClaim(
                managementContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            var claim = new CancelAfterCommittedClaimService(realClaim, clock);
            var printers = new Mock<IPrintersService>();
            printers.Setup(service => service.UploadAndStartPrintAsync(
                    fixture.PrinterId,
                    It.IsAny<string>(),
                    It.IsAny<Stream>(),
                    It.IsAny<IProgress<UploadAndPrintStage>?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(UploadAndPrintResult.Ok("backend-job-committed-claim"));
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers.Object,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claim,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator(),
                timeProvider: clock);
            await using ServiceProvider provider = CreateBackendStartConsumerProvider(management);
            var consumer = new BackendStartCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendStartCommandConsumerService>.Instance,
                DefaultBackendTimeoutSettings,
                timeProvider: clock);

            await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

            claimCancellationObserved = claim.CancellationObserved;
            claimCancellationObserved.Should().BeTrue();
            printers.VerifyNoOtherCalls();
            Guid attemptId;
            await using (AppDbContext verify = CreateContext())
            {
                QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
                    candidate => candidate.EventType ==
                        BedClearAcknowledgementService.BackendStartCommandEventType);
                command.Status.Should().Be(QueueOutboxEventStatus.Processing);
                command.FailureCode.Should().Be("backend_outcome_unknown");
                command.RetryAfterUtc.Should().BeNull();
                BedClearCommandRecord bedClearCommand = await verify.BedClearCommandRecords
                    .SingleAsync(candidate => candidate.OutboxEventId == command.Id);
                bedClearCommand.Status.Should().Be(BedClearCommandStatus.Claimed);
                bedClearCommand.DispatchAttemptId.Should().NotBeNull();
                attemptId = bedClearCommand.DispatchAttemptId!.Value;
            }

            BackendStartOutcome resumed = await management.DispatchJobWithAckAsync(
                fixture.JobId.ToString(),
                "operator-1",
                fixture.AckKey,
                CancellationToken.None);

            resumed.Status.Should().Be(BackendStartStatus.Accepted);
            resumed.AttemptId.Should().Be(attemptId);
            claim.AcquireClaimCount.Should().Be(1);
            printers.Verify(service => service.UploadAndStartPrintAsync(
                fixture.PrinterId,
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Conflict)]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_RealOctoPrintExplicit4xx_ReleasesAndRearms(
        HttpStatusCode statusCode)
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-octoprint-rejection-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            DispatchClaimResult claim;
            Printer printer;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(
                    seed,
                    withAck: true,
                    backend: PrinterBackend.OctoPrint,
                    credential: new PrinterCredential { ApiKey = "test-key" });
                printer = await seed.Printers.SingleAsync(
                    candidate => candidate.Id == fixture.PrinterId);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
                claim = await CreateClaim(
                        seed,
                        DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                    .AcquireClaimAsync(new DispatchClaimRequest(
                        fixture.JobId,
                        fixture.PrinterId,
                        "operator-1",
                        "BedClear",
                        fixture.AckKey,
                        null,
                        null));
                claim.Success.Should().BeTrue(claim.ErrorDetail);
                await seed.SaveChangesAsync();
            }

            using var handler = new HistoryAuthorityHandler(
                _ => new HttpResponseMessage(statusCode));
            using var http = new HttpClient(handler);
            var adapter = new OctoPrintClient(
                http,
                NullLogger<OctoPrintClient>.Instance,
                new BackendTimeoutSettings());
            await using AppDbContext managementContext = CreateContext();
            PrintersService printers = CreateConcreteUploadPrintersService(
                managementContext,
                printer,
                adapter);
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            DispatchClaimService claimService = CreateClaim(
                managementContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claimService,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator());
            ServiceProvider provider = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
                .AddSingleton<IPrintJobManagementService>(management)
                .BuildServiceProvider();
            await using (provider)
            {
                var consumer = new BackendStartCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendStartCommandConsumerService>.Instance,
                    DefaultBackendTimeoutSettings);
                await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
            }

            await using AppDbContext verify = CreateContext();
            QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts
                .SingleAsync(candidate => candidate.Id == claim.Attempt!.Id);
            PrintJob job = await verify.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
            BedClearCommandRecord firstAcknowledgement =
                await verify.BedClearCommandRecords.SingleAsync(
                    candidate => candidate.DispatchAttemptId == attempt.Id);
            attempt.Outcome.Should().Be(DispatchAttemptOutcome.FailedBeforeStart);
            attempt.RequiresReconciliation.Should().BeFalse();
            job.Status.Should().Be(PrintJobStatus.Assigned);
            state.ActiveDispatchAttemptId.Should().BeNull();
            firstAcknowledgement.Status.Should().Be(BedClearCommandStatus.Rejected);
            handler.RequestPaths.Should().ContainSingle("/api/files/local");

            var acknowledgement = new BedClearAcknowledgementService(
                verify,
                new DbOutboxSequenceAllocator(),
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId),
                NullLogger<BedClearAcknowledgementService>.Instance,
                DispatchTestDoubles.TelemetryFreshnessPolicy(),
                DispatchTestDoubles.ValidByteIntegrityVerifier());
            AcknowledgeBedClearResult retry = await acknowledgement.AcknowledgeAsync(
                new AcknowledgeBedClearRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-2",
                    $"retry-{(int)statusCode}",
                    state.RowVersion,
                    printer.ConfigurationRevision,
                    job.RowVersion));
            retry.Outcome.Should().Be(BedClearAckOutcome.Accepted, retry.ErrorDetail);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_RealOctoPrintPostSendLoss_SendsOnceAndRetainsFences()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-octoprint-response-loss-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            DispatchClaimResult claim;
            Printer printer;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(
                    seed,
                    withAck: true,
                    backend: PrinterBackend.OctoPrint,
                    credential: new PrinterCredential { ApiKey = "test-key" });
                printer = await seed.Printers.SingleAsync(
                    candidate => candidate.Id == fixture.PrinterId);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
                claim = await CreateClaim(
                        seed,
                        DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                    .AcquireClaimAsync(new DispatchClaimRequest(
                        fixture.JobId,
                        fixture.PrinterId,
                        "operator-1",
                        "BedClear",
                        fixture.AckKey,
                        null,
                        null));
                claim.Success.Should().BeTrue(claim.ErrorDetail);
                await seed.SaveChangesAsync();
            }

            int requestCount = 0;
            using var handler = new AsyncMessageHandler(async (request, ct) =>
            {
                requestCount++;
                _ = await request.Content!.ReadAsByteArrayAsync(ct);
                throw new HttpRequestException(
                    "Connection reset after request body was sent.",
                    new IOException("response lost"));
            });
            using var http = new HttpClient(handler);
            var adapter = new OctoPrintClient(
                http,
                NullLogger<OctoPrintClient>.Instance,
                new BackendTimeoutSettings());
            await using AppDbContext managementContext = CreateContext();
            PrintersService printers = CreateConcreteUploadPrintersService(
                managementContext,
                printer,
                adapter);
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            DispatchClaimService claimService = CreateClaim(
                managementContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claimService,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator());
            ServiceProvider provider = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
                .AddSingleton<IPrintJobManagementService>(management)
                .BuildServiceProvider();
            await using (provider)
            {
                var consumer = new BackendStartCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendStartCommandConsumerService>.Instance,
                    DefaultBackendTimeoutSettings);
                await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
            }

            requestCount.Should().Be(1);
            await AssertIndeterminateFencesAsync(fixture, claim.Attempt!.Id);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_RealMoonraker502_RetainsFences()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-moonraker-502-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            DispatchClaimResult claim;
            Printer printer;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(
                    seed,
                    withAck: true,
                    backend: PrinterBackend.Moonraker);
                printer = await seed.Printers.SingleAsync(
                    candidate => candidate.Id == fixture.PrinterId);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
                claim = await CreateClaim(
                        seed,
                        DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                    .AcquireClaimAsync(new DispatchClaimRequest(
                        fixture.JobId,
                        fixture.PrinterId,
                        "operator-1",
                        "BedClear",
                        fixture.AckKey,
                        null,
                        null));
                claim.Success.Should().BeTrue(claim.ErrorDetail);
            }

            using var handler = new HistoryAuthorityHandler(
                _ => new HttpResponseMessage(HttpStatusCode.BadGateway));
            using var http = new HttpClient(handler);
            var adapter = new MoonrakerClient(
                http,
                NullLogger<MoonrakerClient>.Instance,
                new BackendTimeoutSettings());
            await using AppDbContext managementContext = CreateContext();
            PrintersService printers = CreateConcreteUploadPrintersService(
                managementContext,
                printer,
                adapter);
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            DispatchClaimService claimService = CreateClaim(
                managementContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claimService,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator());
            ServiceProvider provider = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
                .AddSingleton<IPrintJobManagementService>(management)
                .BuildServiceProvider();
            await using (provider)
            {
                var consumer = new BackendStartCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendStartCommandConsumerService>.Instance,
                    DefaultBackendTimeoutSettings);
                await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
            }

            handler.RequestPaths.Should().ContainSingle("/server/files/upload");
            await AssertIndeterminateFencesAsync(fixture, claim.Attempt!.Id);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_DisconnectOrFailedBookkeepingAfterSend_ReturnsNamedUnknownWithoutReplay(bool disconnect)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "exact-print")).Should().BeTrue();
        string printerName = await db.Printers.Where(p => p.Id == fixture.PrinterId).Select(p => p.Name).SingleAsync();
        using var request = new CancellationTokenSource();
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (disconnect)
                {
                    request.Cancel();
                }
            })
            .ReturnsAsync(BackendControlOutcome.Accepted());
        var allocator = new Mock<IDbOutboxSequenceAllocator>();
        allocator.Setup(a => a.AllocateAsync(It.IsAny<AppDbContext>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateException("Bookkeeping unavailable"));
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider(),
                disconnect ? null : allocator.Object));
        controller.HttpContext.RequestAborted = request.Token;

        ObjectResult response = (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Subject;

        response.StatusCode.Should().Be(503);
        ReadResponseProperty(response, "status").Should().Be("unknown");
        ReadResponseProperty(response, "message").Should().Contain(printerName).And.Contain("abort");
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        if (!disconnect)
        {
            // Best-effort registration and post-send settlement both fail, but delivery happens only once.
            allocator.Verify(a => a.AllocateAsync(It.IsAny<AppDbContext>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Printing);
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_BusySqliteWriter_DeliversBeforeWriterReleasesWithoutLateRegistration()
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "exact-print")).Should().BeTrue();
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Callback(() => delivered.SetResult())
            .Returns(reply.Task);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider()));
        await using AppDbContext writer = CreateContext();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        Task<IActionResult> send = Task.Run(async () => await controller.AbortPrintAsync(fixture.JobId));
        Task first = await Task.WhenAny(delivered.Task, Task.Delay(TimeSpan.FromSeconds(3)));
        await transaction.RollbackAsync();
        reply.SetResult(BackendControlOutcome.Accepted());
        (await send).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        first.Should().BeSameAs(delivered.Task);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        await using AppDbContext check = CreateContext();
        await AssertAbortedOnceAsync(check, fixture.JobId, claim.Attempt.Id);
        (await check.QueueDispatchOutbox.AnyAsync(c => c.FailureCode == "abort_in_flight")).Should().BeFalse();
    }

    [Theory]
    [InlineData("lookup-disconnect")]
    [InlineData("lookup-failure")]
    [InlineData("lookup-callback")]
    [InlineData("overlap-accepted")]
    [InlineData("overlap-unknown")]
    [InlineData("provider-disconnect")]
    [InlineData("provider-timeout")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_InterruptedDelivery_NeverRequeuesUnlessProviderInvoked(string interruption)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid-7", "model.gcode")).Should().BeTrue();
        var clock = new ManualTimeProvider();
        using var request = new CancellationTokenSource();
        var lookup = new TaskCompletionSource<Printer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var repository = new Mock<IPrintersRepository>();
        repository.Setup(r => r.FindByIdAsync(fixture.PrinterId, It.IsAny<CancellationToken>())).Returns(lookup.Task);
        var client = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        var lostReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Setup(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                if (interruption == "provider-timeout")
                {
                    clock.Advance(TimeSpan.FromSeconds(21));
                }
                else
                {
                    request.Cancel();
                }
            })
            .Returns(lostReply.Task);
        Printer printer = await db.Printers.SingleAsync(p => p.Id == fixture.PrinterId);
        var firstReply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstClient = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        Task<IActionResult>? firstSend = null;
        if (interruption is "overlap-accepted" or "overlap-unknown")
        {
            firstClient.Setup(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
                .Returns(firstReply.Task);
            PrintersService first = CreateConcreteHistoryPrintersService(db, printer, null, control: firstClient.Object);
            JobQueueController earlier = CreateJobQueueController(
                CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
                controls: CreateOperatorControls(fixture.PrinterId, first, clock));
            firstSend = earlier.AbortPrintAsync(fixture.JobId);
            firstClient.Verify(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        PrintersService service = CreateConcreteHistoryPrintersService(db, printer, null, repository.Object, client.Object);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, service, clock));
        controller.HttpContext.RequestAborted = request.Token;
        Task<IActionResult> send = controller.AbortPrintAsync(fixture.JobId);
        repository.Verify(r => r.FindByIdAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Once);
        bool duringProvider = interruption is "provider-disconnect" or "provider-timeout";
        if (interruption == "lookup-callback" || firstSend is not null)
        {
            await using AppDbContext callback = CreateContext();
            (await CreateCompletionService(callback).MarkCurrentJobAsFailedAsync(
                fixture.PrinterId, "cancelled", new("model.gcode") { IsCancellation = true })).Should().BeFalse();
        }

        if (interruption is "lookup-disconnect" or "lookup-callback" || firstSend is not null)
        {
            request.Cancel();
        }
        else if (interruption == "lookup-failure")
        {
            lookup.SetException(new SqliteException("Printer read failed.", 5));
        }
        else
        {
            lookup.SetResult(printer);
        }

        (await send.WaitAsync(TimeSpan.FromSeconds(5))).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        lookup.TrySetResult(printer);
        lostReply.SetResult(false);
        var probes = new Mock<IPrintersService>(MockBehavior.Strict);
        probes.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, true, "idle"));
        probes.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, "uid-7", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryJob { JobId = "uid-7", Filename = "model.gcode", Status = "cancelled" });
        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
            .AddSingleton(probes.Object)
            .BuildServiceProvider();
        using var consumer = new BackendControlCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance, clock);
        if (firstSend is not null)
        {
            clock.Advance(TimeSpan.FromSeconds(5));
            await consumer.RecoverStaleLeasesAsync(default);
            await using AppDbContext pending = CreateContext();
            (await pending.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
            (await pending.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
            QueueDispatchOutbox earlier = await pending.QueueDispatchOutbox
                .Where(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType)
                .OrderBy(c => c.Sequence).FirstAsync();
            earlier.PayloadJson.Should().Contain("\"cancellationObserved\":true");
            bool accepted = interruption == "overlap-accepted";
            firstReply.SetResult(accepted);
            (await firstSend).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(accepted ? 200 : 503);
        }

        clock.Advance(TimeSpan.FromMinutes(6));
        await consumer.RecoverStaleLeasesAsync(default);
        await using AppDbContext check = CreateContext();
        PrintJobStatus expected = duringProvider || firstSend is not null ? PrintJobStatus.Queued :
            interruption == "lookup-callback" ? PrintJobStatus.Failed : PrintJobStatus.Printing;
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(expected);
        (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should()
            .Be(expected == PrintJobStatus.Printing ? claim.Attempt.Id : null);
        client.Verify(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(duringProvider ? 1 : 0));
        probes.Verify(p => p.GetHistoryJobAsync(fixture.PrinterId, "uid-7", It.IsAny<CancellationToken>()),
            Times.Exactly(duringProvider || interruption == "overlap-unknown" ? 1 : 0));
        if (firstSend is not null)
        {
            firstClient.Verify(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()), Times.Once);
            await AssertAbortedOnceAsync(check, fixture.JobId, claim.Attempt.Id);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_LostRegistrationAck_OnlySettlesAnActualResponse(bool delivered, bool disconnect)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid-7")).Should().BeTrue();
        var clock = new ManualTimeProvider();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, true, "idle"));
        printers.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, "uid-7", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryJob { JobId = "uid-7", Filename = "model.gcode", Status = "cancelled" });
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => delivered ? BackendControlOutcome.Accepted() : throw new InvalidOperationException("Sender failed"));
        using var request = new CancellationTokenSource();
        var lostAck = new LostRegistrationAckInterceptor(disconnect ? request : null);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock, race: lostAck));
        controller.HttpContext.RequestAborted = request.Token;
        (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should()
            .Be(delivered ? 200 : disconnect ? 503 : 500);
        lostAck.Thrown.Should().BeTrue();
        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        using var consumer = new BackendControlCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance, clock);
        clock.Advance(TimeSpan.FromMinutes(6));
        await consumer.RecoverStaleLeasesAsync(default);
        await using AppDbContext check = CreateContext();
        QueueDispatchOutbox receipt = await check.QueueDispatchOutbox.SingleAsync(
            c => c.EventType == BackendControlCommandConsumerService.ObservationEventType);
        if (delivered)
        {
            await AssertAbortedOnceAsync(check, fixture.JobId, claim.Attempt.Id);
        }
        else
        {
            (await check.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
            (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
            receipt.FailureCode.Should().Be(disconnect ? "abort_not_sent" : "manual_control_reconciliation_required");
        }

        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()),
            Times.Exactly(disconnect ? 0 : 1));
        printers.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("pause-first")]
    [InlineData("between-reads")]
    [InlineData("abort-first")]
    [InlineData("sequential")]
    [InlineData("leased")]
    [InlineData("replacement")]
    [InlineData("reused-id")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_OverlappingPause_RequeuesOnlyOriginalPrint(string order)
    {
        await using AppDbContext db = CreateContext();
        Guid printerId = (await SeedCalibrationArtifactOnlyAsync(db)).PrinterId;
        PrintJobCompletionService completion = CreateCompletionService(db);
        const string file = "external.gcode";
        (await completion.EnsureExternalPrintJobExistsAsync(printerId, file)).Should().BeTrue();
        PrintJob original = await db.PrintJobs.SingleAsync();
        original.ExternalJobId = "original-external";
        await db.SaveChangesAsync();
        var printers = new Mock<IPrintersService>();
        var pause = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var abort = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .Returns(pause.Task);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(abort.Task);
        var race = new AbortRaceInterceptor();
        OperatorPrintControlService controls = CreateOperatorControls(printerId, printers.Object, new ManualTimeProvider(), race: race);
        JobQueueController jobs = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db, controls: controls);
        var analytics = new JobQueueAnalyticsController(
            CreateManagementService(db), Mock.Of<IJobCostCalculationService>(),
            NullLogger<JobQueueAnalyticsController>.Instance, db, operatorControls: controls)
        {
            ControllerContext = jobs.ControllerContext,
        };
        if (order == "leased")
        {
            printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Resume, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            (await analytics.ResumeJobAsync(original.Id.ToString())).Should().BeAssignableTo<ObjectResult>();
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().NotBeNull();
        }

        Task<IActionResult> pauseRequest = analytics.PauseJobAsync(original.Id.ToString());
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()), Times.Once);
        if (order == "sequential")
        {
            pause.SetResult(BackendControlOutcome.Accepted());
            await pauseRequest;
        }

        Task<IActionResult> abortRequest = jobs.AbortPrintAsync(original.Id);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        if (order is "abort-first" or "between-reads")
        {
            var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (order == "between-reads")
            {
                race.BeforeJobRead = async () =>
                {
                    reading.SetResult();
                    await resume.Task.WaitAsync(TimeSpan.FromSeconds(10));
                };
            }

            abort.SetResult(BackendControlOutcome.Accepted());
            if (order == "between-reads")
            {
                await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
                pause.SetResult(BackendControlOutcome.Accepted());
                await pauseRequest;
                resume.SetResult();
            }

            await abortRequest;
        }

        pause.TrySetResult(BackendControlOutcome.Accepted());
        (await pauseRequest).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        Guid firstAttempt = (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).Id;
        if (order is "replacement" or "reused-id")
        {
            await using AppDbContext other = CreateContext();
            PrintJobCompletionService replacement = CreateCompletionService(other);
            (await replacement.MarkCurrentJobAsFailedAsync(printerId, "error", new(file, firstAttempt))).Should().BeTrue();
            if (order == "replacement")
            {
                (await replacement.EnsureExternalPrintJobExistsAsync(printerId, file)).Should().BeTrue();
            }
            else
            {
                PrintJob reused = await other.PrintJobs.SingleAsync();
                reused.Status = PrintJobStatus.Printing;
                reused.ActualEndTime = null;
                await other.SaveChangesAsync();
            }

            Guid nextId = await other.PrintJobs.WhereOccupiesPrinter().Select(j => j.Id).SingleAsync();
            (await analytics.PauseJobAsync(nextId.ToString())).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        }

        abort.TrySetResult(BackendControlOutcome.Accepted());
        (await abortRequest).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        await using AppDbContext check = CreateContext();
        PrinterDispatchState state = await check.PrinterDispatchStates.SingleAsync();
        if (order is "replacement" or "reused-id")
        {
            state.ActiveDispatchAttemptId.Should().NotBeNull();
            state.ActiveDispatchAttemptId.Should().NotBe(firstAttempt);
            (await check.PrintJobs.WhereOccupiesPrinter().SingleAsync()).Status.Should().Be(PrintJobStatus.Paused);
            (await check.QueueOperationAudits.AnyAsync(a => a.Operation == QueueAuditOperations.JobAbort)).Should().BeFalse();
            return;
        }

        await AssertAbortedOnceAsync(check, original.Id, firstAttempt);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_OwnedEndpointRestoredDuringDelivery_DoesNotReleaseOriginalPrint()
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid-7", "model.gcode")).Should().BeTrue();
        Printer printer = await db.Printers.SingleAsync();
        string original = printer.ServerUrl;
        long configuration = printer.ConfigurationRevision;
        var repository = new Mock<IPrintersRepository>();
        repository.Setup(r => r.FindByIdAsync(fixture.PrinterId, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            printer.ServerUrl = "http://replacement.invalid";
            await db.SaveChangesAsync();
            return printer;
        });
        var client = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        client.Setup(c => c.CancelAsync(It.Is<string>(url => url.Contains("replacement.invalid")),
                It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                printer.ServerUrl = original;
                await db.SaveChangesAsync();
                return true;
            });
        PrintersService service = CreateConcreteHistoryPrintersService(db, printer, null, repository.Object, client.Object);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, service, new ManualTimeProvider()));

        (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        client.Verify(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()), Times.Once);
        printer.ConfigurationRevision.Should().Be(configuration);
        await using AppDbContext check = CreateContext();
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
        (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
        (await check.QueueDispatchOutbox.AnyAsync(e => e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted ||
            e.FailureCode == "abort_in_flight")).Should().BeFalse();
    }

    [Theory]
    [InlineData("acquisition")]
    [InlineData("acquisition-reused-id")]
    [InlineData("server-url")]
    [InlineData("backend-port")]
    [InlineData("server-url-restored")]
    [InlineData("backend-port-restored")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_OverlappingPause_SettlesOnlyTheSamePrintAndEndpoint(string scenario)
    {
        await using AppDbContext db = CreateContext();
        Guid printerId = (await SeedCalibrationArtifactOnlyAsync(db)).PrinterId;
        const string file = "external.gcode";
        (await CreateCompletionService(db).EnsureExternalPrintJobExistsAsync(printerId, file)).Should().BeTrue();
        PrintJob original = await db.PrintJobs.SingleAsync();
        original.ExternalJobId = "original-external";
        Printer printer = await db.Printers.SingleAsync();
        string originalServerUrl = printer.ServerUrl;
        printer.BackendPort = 7125;
        await db.SaveChangesAsync();
        long configuration = printer.ConfigurationRevision;

        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abort = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Callback(() => sent.TrySetResult()).Returns(abort.Task);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        var clock = new ManualTimeProvider();
        var snapshot = scenario is "acquisition" or "acquisition-reused-id" ? new OverlappingPauseSnapshotBarrier() : null;
        JobQueueController jobs = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(printerId, printers.Object, clock, race: snapshot));
        var analytics = new JobQueueAnalyticsController(
            CreateManagementService(db), Mock.Of<IJobCostCalculationService>(),
            NullLogger<JobQueueAnalyticsController>.Instance, db, operatorControls: CreateOperatorControls(printerId, printers.Object, clock))
        {
            ControllerContext = jobs.ControllerContext,
        };

        Task<IActionResult> request = jobs.AbortPrintAsync(original.Id);
        if (snapshot is not null)
        {
            await snapshot.ReadingJob.Task.WaitAsync(TimeSpan.FromSeconds(10));
            sent.Task.IsCompleted.Should().BeFalse();
        }
        else
        {
            await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (scenario is "server-url" or "server-url-restored")
            {
                printer.ServerUrl = "http://replacement.invalid";
            }
            else
            {
                printer.BackendPort = 7126;
            }

            await db.SaveChangesAsync();
            printer.ConfigurationRevision.Should().Be(configuration);
        }

        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await analytics.PauseJobAsync(original.Id.ToString())).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        QueueDispatchAttempt claim = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        claim.StartPathKind.Should().Be("ExternalControlOwnership");
        claim.PrinterConfigRevision.Should().Be(configuration);
        claim.JobRowVersionAtClaim.Should().Equal(RevisionETag.EncodeBytes(original.Revision));
        PrintJob paused = await db.PrintJobs.AsNoTracking().SingleAsync();
        paused.Status.Should().Be(PrintJobStatus.Paused);
        paused.Revision.Should().BeGreaterThan(original.Revision);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Id);
        snapshot?.Resume.TrySetResult();
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Guid expectedOwner = claim.Id;
        if (scenario == "acquisition-reused-id")
        {
            await using AppDbContext other = CreateContext();
            (await CreateCompletionService(other).MarkCurrentJobAsFailedAsync(printerId, "error", new(file, claim.Id))).Should().BeTrue();
            PrintJob reused = await other.PrintJobs.SingleAsync();
            reused.Status = PrintJobStatus.Printing;
            reused.ActualEndTime = null;
            await other.SaveChangesAsync();
            (await analytics.PauseJobAsync(original.Id.ToString())).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
            expectedOwner = await other.QueueDispatchAttempts.Where(a => a.Id != claim.Id).Select(a => a.Id).SingleAsync();
        }
        else if (scenario is "server-url-restored" or "backend-port-restored")
        {
            // The live endpoint now matches Abort again; only Pause's claim can distinguish the other device.
            printer.ServerUrl = originalServerUrl;
            printer.BackendPort = 7125;
            await db.SaveChangesAsync();
            printer.ConfigurationRevision.Should().Be(configuration);
        }

        abort.SetResult(BackendControlOutcome.Accepted());
        (await request).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()),
            Times.Exactly(scenario == "acquisition-reused-id" ? 2 : 1));
        printers.VerifyNoOtherCalls();
        await using AppDbContext check = CreateContext();
        if (scenario == "acquisition")
        {
            await AssertAbortedOnceAsync(check, original.Id, claim.Id);
            return;
        }

        PrinterDispatchState state = await check.PrinterDispatchStates.SingleAsync();
        state.ActiveJobId.Should().Be(original.Id);
        state.ActiveDispatchAttemptId.Should().Be(expectedOwner);
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Paused);
        (await check.QueueDispatchAttempts.SingleAsync(a => a.Id == expectedOwner)).BackendCallPhase.Should().Be(DispatchBackendCallPhase.PostAccept);
        (await check.QueueOperationAudits.AnyAsync(a => a.Operation == QueueAuditOperations.JobAbort)).Should().BeFalse();
        (await check.QueueDispatchOutbox.AnyAsync(e => e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().BeFalse();
    }

    private sealed class OverlappingPauseSnapshotBarrier : DbCommandInterceptor
    {
        public TaskCompletionSource ReadingJob { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DbContext? _ownershipContext;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // Skip ResolveJobPrinterAsync's earlier job lookup; only block the snapshot in the ownership context.
            if (command.CommandText.Contains("\"PrinterDispatchStates\"", StringComparison.Ordinal))
            {
                _ownershipContext = eventData.Context;
            }

            if (_ownershipContext is not null && _ownershipContext == eventData.Context &&
                command.CommandText.Contains("\"PrintJobs\"", StringComparison.Ordinal) && ReadingJob.TrySetResult())
            {
                await Resume.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }

            return result;
        }
    }

    [Theory]
    [InlineData("paused", "standby", PrintJobStatus.Paused)]
    [InlineData("paused", "idle", PrintJobStatus.Paused)]
    [InlineData("paused", "cancelled", PrintJobStatus.Failed)]
    [InlineData("paused", "error", PrintJobStatus.Failed)]
    [InlineData("printing", "standby", PrintJobStatus.Completed)]
    [Trait("Category", "DbHeavy")]
    public async Task MoonrakerSubscription_TransitionWithoutAbort_OnlyCreditsPrintingSource(
        string previous, string terminal, PrintJobStatus expected)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        const string file = "parts/model.gcode";
        (await claims.RecordBackendAcceptedAsync(attemptId, "uid-7", file)).Should().BeTrue();
        if (previous == "paused")
        {
            var printers = new Mock<IPrintersService>(MockBehavior.Strict);
            printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            var controls = CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider());
            JobQueueController controller = CreateJobQueueController(
                CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db, controls: controls);
            (await controls.ExecuteAsync(controller.User, fixture.PrinterId, BackendControlOperation.Pause, default))
                .Accepted.Should().BeTrue();
            printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()), Times.Once);
        }

        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
            .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
            .BuildServiceProvider();
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new HistoryAuthorityHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        using var subscription = new MoonrakerSubscriptionService(CreateHubContext(), provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<MoonrakerSubscriptionService>.Instance, http.Object, Mock.Of<IPrinterStatusCacheWriter>());
        foreach (string state in new[] { "printing", previous, terminal })
        {
            await subscription.ProcessStatusUpdateAsync(
                JsonSerializer.SerializeToElement(new { print_stats = new { state, filename = file } }),
                fixture.PrinterId, "http://printer.invalid", null, null, null, null, default);
        }

        await using AppDbContext check = CreateContext();
        PrintJob job = await check.PrintJobs.SingleAsync();
        job.CompletedCopies.Should().Be(expected == PrintJobStatus.Completed ? 1 : 0);
        job.Status.Should().Be(expected);
        (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should()
            .Be(expected == PrintJobStatus.Paused ? attemptId : null);
    }

    [Theory]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Queued)]
    [InlineData("cancelled", "cancelled", true, PrintJobStatus.Queued)]
    [InlineData("complete", "cancelled", false, PrintJobStatus.Completed)]
    [InlineData("error", "cancelled", false, PrintJobStatus.Failed)]
    [InlineData("cancelled", "error", false, PrintJobStatus.Failed)]
    [InlineData("cancelled", "failed", true, PrintJobStatus.Failed)]
    [InlineData("cancelled", "completed", false, PrintJobStatus.Completed)]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Failed, null)]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "different-uid")]
    [InlineData("cancelled", "cancel_timeout", false, PrintJobStatus.Printing)]
    [InlineData("cancelled", "unknown", false, PrintJobStatus.Failed, "uid-7", true)]
    [InlineData(null, "unknown", false, PrintJobStatus.Printing, "uid-7", true)]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", true, "printing")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", true, "paused")]
    [InlineData("cancelled", "unknown", false, PrintJobStatus.Failed, "uid-7", true, "offline")]
    [InlineData("cancelled", "unknown", false, PrintJobStatus.Failed, "uid-7", true, "idle", "paused")]
    [InlineData("cancelled", "unknown", false, PrintJobStatus.Failed, "uid-7", true, "idle", "poll-race")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "idle", "accepted")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "idle", "lost")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Failed, "uid-7", false, "idle", "rejected")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "idle", "second-rejected")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "idle", "reject-during-marker")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Failed, "uid-7", false, "idle", "crash")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "printing", "crash")]
    [InlineData("cancelled", "unknown", false, PrintJobStatus.Failed, "uid-7", true, "idle", "second-crash")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", true, "idle", "blocked-rejection")]
    [InlineData("complete", "cancelled", false, PrintJobStatus.Completed, "uid-7", false, "idle", "accepted")]
    [InlineData("standby", "cancelled", false, PrintJobStatus.Queued)]
    [InlineData("standby", "completed", false, PrintJobStatus.Completed)]
    [InlineData("Idle", "cancelled", false, PrintJobStatus.Queued)]
    [InlineData("StAnDbY", "cancelled", false, PrintJobStatus.Queued)]
    [InlineData("READY", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "READY", "prusalink")]
    [InlineData("operational", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "operational", "octoprint")]
    [InlineData("FINISHED", "cancelled", false, PrintJobStatus.Completed, "uid-7", false, "finished", "prusalink")]
    [InlineData("ERROR", "cancelled", false, PrintJobStatus.Failed, "uid-7", false, "idle", "prusalink")]
    [InlineData("STOPPED", "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "STOPPED", "prusalink")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "STOPPED", "prusalink")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Printing, "different-uid", false, "STOPPED", "prusalink")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Queued, "uid-7", false, "error")]
    [InlineData(null, "error", false, PrintJobStatus.Failed, "uid-7", false, "error")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Printing, "different-uid", false, "error")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "error", "stale")]
    [InlineData("STOPPED", "unknown", false, PrintJobStatus.Printing, "uid-7", false, "STOPPED", "prusalink")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "idle", "stale")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "idle", "near-zero")]
    [InlineData(null, "completed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "stale")]
    [InlineData(null, "completed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "changed-before-probe")]
    [InlineData(null, "failed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "changed-before-probe")]
    [InlineData(null, "completed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "restored-during-detail")]
    [InlineData(null, "failed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "restored-during-detail")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "idle", "restored-during-detail")]
    [InlineData(null, "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "idle", "restored-after-probe")]
    [InlineData(null, "completed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "restored-after-probe")]
    [InlineData(null, "failed", false, PrintJobStatus.Printing, "uid-7", false, "idle", "restored-after-probe")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "printing", "rejected")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", false, "paused", "rejected")]
    [InlineData("cancelled", "cancelled", false, PrintJobStatus.Printing, "uid-7", true, "paused", "rejected")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_UnknownResponse_RequiresExactCancellationHistory(
        string? terminal, string historyStatus, bool historyFirst, PrintJobStatus expected,
        string? returnedId = "uid-7", bool expired = false, string printerState = "idle", string scenario = "normal")
    {
        await using AppDbContext db = CreateContext();
        PrinterBackend? backend = scenario switch
        {
            "prusalink" => PrinterBackend.PrusaLink,
            "octoprint" => PrinterBackend.OctoPrint,
            _ => null,
        };
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true, backend: backend);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        const string file = "parts/model.gcode";
        (await claims.RecordBackendAcceptedAsync(attemptId, returnedId is null ? null : "uid-7", file)).Should().BeTrue();
        var clock = new ManualTimeProvider();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var reply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(reply.Task);
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, printerState != "offline", printerState));
        var detail = new HistoryJob
        {
            JobId = returnedId ?? "",
            Filename = file,
            Status = historyStatus,
            StartTime = scenario switch
            {
                "stale" => new DateTimeOffset(claim.Attempt.ClaimedAtUtc).ToUnixTimeSeconds() - 60,
                "near-zero" => double.Epsilon,
                "changed-before-probe" or "restored-during-detail" => new DateTimeOffset(claim.Attempt.ClaimedAtUtc).ToUnixTimeSeconds() + 60,
                _ => 0,
            },
        };
        printers.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, "uid-7", It.IsAny<CancellationToken>())).ReturnsAsync(detail);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        bool second = scenario is "second-rejected" or "reject-during-marker" or "second-crash";
        bool held = second || scenario is "accepted" or "lost" or "rejected" or "blocked-rejection" or "crash";
        if (second)
        {
            printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Unknown("Lost first reply"));
            (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
            printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .Returns(reply.Task);
        }

        Times sends = Times.Exactly(second ? 2 : 1);
        if (!held)
        {
            reply.SetResult(BackendControlOutcome.Unknown("Lost response"));
        }

        Task<IActionResult> send = controller.AbortPrintAsync(fixture.JobId);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), sends);
        if (!held)
        {
            (await send).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        }

        var race = new AbortRaceInterceptor();
        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString).AddInterceptors(race, new OrphanRaceInterceptor(race)))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        var scopes = provider.GetRequiredService<IServiceScopeFactory>();
        var consumer = new BackendControlCommandConsumerService(
            scopes, NullLogger<BackendControlCommandConsumerService>.Instance, clock);
        var http = new Mock<IHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<string>()))
            .Returns(() => new HttpClient(new HistoryAuthorityHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
        using var subscription = new MoonrakerSubscriptionService(CreateHubContext(), scopes,
            NullLogger<MoonrakerSubscriptionService>.Instance, http.Object, Mock.Of<IPrinterStatusCacheWriter>());
        async Task NotifyAsync(string state) => await subscription.ProcessStatusUpdateAsync(
            JsonSerializer.SerializeToElement(new { print_stats = new { state, filename = file } }),
            fixture.PrinterId, "http://printer.invalid", null, null, null, null, default);
        if (backend is null)
        {
            await NotifyAsync("printing");
            await NotifyAsync("printing");
        }
        if (scenario == "paused")
        {
            printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            (await CreateOperatorControls(fixture.PrinterId, printers.Object, clock)
                .ExecuteAsync(controller.User, fixture.PrinterId, BackendControlOperation.Pause, default)).Accepted.Should().BeTrue();
            await NotifyAsync("paused");
        }

        if (!held)
        {
            clock.Advance(TimeSpan.FromMinutes(6));
        }

        if (scenario == "poll-race")
        {
            race.BeforeMarkerWrite = async () => await consumer.RecoverStaleLeasesAsync(default);
        }
        else if (scenario == "reject-during-marker")
        {
            race.BeforeMarkerWrite = async () =>
            {
                reply.SetResult(BackendControlOutcome.Rejected("rejected", "Rejected"));
                await send.WaitAsync(TimeSpan.FromSeconds(10));
            };
        }

        if (historyFirst)
        {
            await consumer.RecoverStaleLeasesAsync(default);
        }

        if (terminal is not null && backend is not null)
        {
            // Drive the provider's own callback with the previous filename, without starting polling or WebSockets.
            using IDisposable poller = backend == PrinterBackend.PrusaLink
                ? new PrusaLinkPollingService(CreateHubContext(), scopes,
                    NullLogger<PrusaLinkPollingService>.Instance, Mock.Of<IPrinterStatusCacheWriter>())
                : new OctoPrintPollingService(CreateHubContext(), scopes,
                    NullLogger<OctoPrintPollingService>.Instance, Mock.Of<IPrinterStatusCacheWriter>());
            var callback = poller.GetType().GetMethod("CheckAndSyncJobCompletionAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            object identity = backend == PrinterBackend.PrusaLink
                ? PrinterTerminalObservation.FromPoll(await db.Printers.AsNoTracking().SingleAsync(), file, () => true) with
                {
                    IsCancellation = string.Equals(terminal, "stopped", StringComparison.OrdinalIgnoreCase),
                }
                : file;
            await (Task)callback.Invoke(poller, [fixture.PrinterId, "printing", terminal, identity, CancellationToken.None])!;
        }
        else if (terminal is not null)
        {
            await NotifyAsync(terminal);
            await NotifyAsync("standby");
            race.BeforeMarkerWrite.Should().BeNull();
        }

        bool deferredCallback = terminal is "Idle" or "StAnDbY" or "READY" or "operational" or "STOPPED";
        if (deferredCallback)
        {
            printers.Verify(p => p.GetHistoryJobAsync(fixture.PrinterId, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            await using AppDbContext pending = CreateContext();
            PrintJob active = await pending.PrintJobs.SingleAsync();
            active.Status.Should().Be(PrintJobStatus.Printing);
            active.CompletedCopies.Should().Be(0);
            (await pending.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            QueueDispatchOutbox observation = await pending.QueueDispatchOutbox.SingleAsync(c =>
                c.AttemptId == attemptId && c.EventType == BackendControlCommandConsumerService.ObservationEventType);
            observation.Status.Should().Be(QueueOutboxEventStatus.Processing);
            using JsonDocument payload = JsonDocument.Parse(observation.PayloadJson);
            payload.RootElement.GetProperty("cancellationObserved").GetBoolean().Should().Be(terminal == "STOPPED");
        }

        if (scenario is "crash" or "second-crash")
        {
            reply.SetException(new InvalidOperationException("Sender exited before recording a result."));
            (await send).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(500);
            clock.Advance(TimeSpan.FromMinutes(6));
            await consumer.RecoverStaleLeasesAsync(default);
            if (second)
            {
                QueueDispatchOutbox original = await db.QueueDispatchOutbox.AsNoTracking()
                    .Where(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType)
                    .OrderBy(c => c.Sequence).FirstAsync();
                original.PayloadJson.Should().Contain("\"cancellationObserved\":true");
            }
        }
        else if (held)
        {
            if (scenario != "reject-during-marker")
            {
                reply.SetResult(scenario switch
                {
                    "accepted" => BackendControlOutcome.Accepted(),
                    "rejected" or "second-rejected" or "blocked-rejection" => BackendControlOutcome.Rejected("rejected", "Rejected"),
                    _ => BackendControlOutcome.Unknown("Lost response"),
                });
            }

            (await send).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(
                scenario == "accepted" ? 200 : scenario == "lost" ? 503 : 502);
            if (scenario == "blocked-rejection")
            {
                await using AppDbContext barrier = CreateContext();
                PrinterDispatchState owner = await barrier.PrinterDispatchStates.SingleAsync();
                owner.PhysicalControlCommandId = Guid.NewGuid();
                owner.PhysicalControlAttemptId = attemptId;
                owner.PhysicalControlOperation = "pause";
                owner.PhysicalControlStartedAtUtc = clock.GetUtcNow().UtcDateTime;
                await barrier.SaveChangesAsync();
                await consumer.RecoverStaleLeasesAsync(default);
                QueueDispatchOutbox blocked = await barrier.QueueDispatchOutbox.SingleAsync(
                    c => c.EventType == BackendControlCommandConsumerService.ObservationEventType);
                blocked.FailureCode.Should().Be("abort_rejected_cancelled");
                blocked.LastAttemptedAtUtc.Should().Be(clock.GetUtcNow().UtcDateTime);
            }

            await consumer.RecoverStaleLeasesAsync(default);
            clock.Advance(TimeSpan.FromMinutes(6));
        }

        if (expired)
        {
            clock.Advance(TimeSpan.FromHours(24));
        }

        if (scenario == "changed-before-probe")
        {
            (await db.Printers.SingleAsync()).ServerUrl = "http://b.invalid";
            await db.SaveChangesAsync();
        }
        else if (scenario is "restored-during-detail" or "restored-after-probe")
        {
            async Task RestoreEndpointAsync()
            {
                Printer printer = await db.Printers.SingleAsync();
                string original = printer.ServerUrl;
                printer.ServerUrl = "http://b.invalid";
                await db.SaveChangesAsync();
                printer.ServerUrl = original;
                await db.SaveChangesAsync();
            }

            printers.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, "uid-7", It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    if (scenario == "restored-after-probe")
                    {
                        race.BeforeOrphanCommit = RestoreEndpointAsync;
                    }
                    else
                    {
                        await RestoreEndpointAsync();
                    }

                    return detail;
                });
        }

        await consumer.RecoverStaleLeasesAsync(default);
        await consumer.ProcessPendingAsync(default);
        await using AppDbContext check = CreateContext();
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(expected);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), sends);
        bool readsHistory = (deferredCallback || terminal is null or "cancelled" or "standby") &&
            returnedId is not null && printerState is "idle" or "READY" or "operational" or "STOPPED" or "error" &&
            scenario is not ("accepted" or "rejected" or "blocked-rejection" or "crash" or "changed-before-probe");
        printers.Verify(p => p.GetHistoryJobAsync(fixture.PrinterId, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Exactly(scenario is "poll-race" or "second-crash" ? 2 : readsHistory ? 1 : 0));
        if (expected == PrintJobStatus.Queued)
        {
            await AssertAbortedOnceAsync(check, fixture.JobId, attemptId);
            return;
        }

        (await check.QueueOperationAudits.AnyAsync(a => a.Operation == QueueAuditOperations.JobAbort &&
            a.Outcome == QueueAuditOutcomes.Success)).Should().BeFalse();
        (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should()
            .Be(expected == PrintJobStatus.Printing ? attemptId : null);
        QueueDispatchOutbox receipt = await check.QueueDispatchOutbox.OrderBy(c => c.Sequence).FirstAsync(
            c => c.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                c.PayloadJson.Contains("\"operation\":\"abort\""));
        if (expected == PrintJobStatus.Printing)
        {
            (await check.PrintJobs.SingleAsync()).CompletedCopies.Should().Be(0);
            race.BeforeOrphanCommit.Should().BeNull();
            if (scenario == "rejected" && !expired)
            {
                receipt.FailureCode.Should().Be("abort_rejected_cancelled");
                printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.AtLeastOnce);
                printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, true, "idle"));
                clock.Advance(TimeSpan.FromMinutes(6));
                await consumer.RecoverStaleLeasesAsync(default);
                (await check.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Failed);
                (await check.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
                printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
                return;
            }

            bool manual = expired || scenario is "crash" or "changed-before-probe" ||
                (scenario == "restored-after-probe" && historyStatus == "cancelled");
            receipt.Status.Should().Be(manual ? QueueOutboxEventStatus.DeadLettered : QueueOutboxEventStatus.Processing);
            receipt.FailureCode.Should().Be(manual ? "manual_control_reconciliation_required" : "backend_control_unknown");
            if (expired && printerState == "printing")
            {
                DateTime acceptedAt = (await check.QueueDispatchAttempts.SingleAsync(a => a.Id == attemptId)).TerminalAtUtc!.Value;
                clock.Advance(TimeSpan.FromDays(31) + (acceptedAt > clock.GetUtcNow().UtcDateTime
                    ? acceptedAt - clock.GetUtcNow().UtcDateTime : TimeSpan.Zero));
                using var pruner = new QueueRetentionPruneService(scopes, Options.Create(new QueueRetentionSettings()),
                    NullLogger<QueueRetentionPruneService>.Instance, clock);
                await pruner.RunOnceAsync(default);
                (await check.QueueDispatchAttempts.AnyAsync(a => a.Id == attemptId)).Should().BeTrue();
                printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                        It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new HistoryListResponse
                    {
                        Count = 1,
                        Jobs = [new HistoryJob { JobId = "uid-7", Filename = file, Status = "cancelled",
                            StartTime = DateTimeOffset.UtcNow.AddHours(-1).ToUnixTimeSeconds(),
                            EndTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }],
                    });
                await using AppDbContext sync = CreateContext();
                PrintJobManagementService manager = CreateManagementService(sync, printers.Object);
                await manager.SyncActiveExternalJobsFromPrintersAsync();
                await manager.SeedHistoryFromPrintersAsync();
                (await sync.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
                (await BackendControlCommandConsumerService.GetAbortHistoryProtectionAsync(sync, await sync.Printers.SingleAsync(), [("uid-7", 0)], default))
                    .Protects("uid-7", (long)claim.Attempt.ClaimedAtUtc.Subtract(DateTime.UnixEpoch).TotalSeconds).Should().BeTrue();
                (await CreateCompletionService(check).SyncOrphanedPrintingJobsAsync(
                    id => FreshPrinterSnapshot(id, "idle"), "test")).Should().Be(0);
                (await CreateCompletionService(check).MarkCurrentJobAsCompletedAsync(fixture.PrinterId, "complete", new(file)))
                    .Should().BeTrue();
                clock.Advance(TimeSpan.FromDays(31));
                await pruner.RunOnceAsync(default);
                (await check.QueueDispatchAttempts.AnyAsync(a => a.Id == attemptId)).Should().BeFalse();
                (await check.QueueDispatchOutbox.AnyAsync(c => c.Id == receipt.Id)).Should().BeFalse();
            }
        }
        else
        {
            receipt.FailureCode.Should().Be("observation_superseded");
            string lifecycle = expected == PrintJobStatus.Completed
                ? DispatchClaimService.EventTypeJobCompleted
                : DispatchClaimService.EventTypeJobFailed;
            (await check.QueueDispatchOutbox.CountAsync(e => e.AttemptId == attemptId && e.EventType == lifecycle)).Should().Be(1);
        }
    }

    [Theory]
    [InlineData("normal")]
    [InlineData("active-sync")]
    [InlineData("full-sync")]
    [InlineData("orphan")]
    [InlineData("unleased-orphan")]
    [InlineData("unleased-orphan-repoint")]
    [InlineData("unleased-orphan-claim-repoint")]
    [InlineData("orphan-first")]
    [InlineData("expired")]
    [InlineData("pruned")]
    [InlineData("reused-id")]
    [InlineData("pending-reuse-completed")]
    [InlineData("pending-reuse-failed")]
    [InlineData("pending-reuse-cancelled")]
    [InlineData("pending-reuse-unknown")]
    [InlineData("pending-same-second")]
    [InlineData("epoch")]
    [InlineData("upgrade-epoch")]
    [InlineData("applied-only")]
    [InlineData("applied-newest")]
    [InlineData("startless")]
    [InlineData("startless-sync")]
    [InlineData("negative-start")]
    [InlineData("negative-start-sync")]
    [InlineData("repointed")]
    [InlineData("repointed-during-import")]
    [InlineData("repointed-restored")]
    [InlineData("upgrade-hash")]
    [InlineData("status-timeout")]
    [InlineData("history-timeout")]
    [InlineData("history-late")]
    [InlineData("history-shutdown")]
    [InlineData("upgrade-applied")]
    [InlineData("upgrade-paused")]
    [InlineData("durable-pending")]
    [InlineData("durable-processing")]
    [InlineData("durable-pending-repoint")]
    [InlineData("durable-processing-repoint")]
    [InlineData("durable-during-send")]
    [InlineData("durable-during-lookup")]
    [InlineData("durable-config-mismatch")]
    [InlineData("durable-processing-reuse")]
    [InlineData("durable-processing-active")]
    [InlineData("durable-processing-failed")]
    [InlineData("durable-processing-error")]
    [InlineData("durable-processing-completed")]
    [InlineData("durable-processing-copy")]
    [InlineData("durable-fresh-completed")]
    [InlineData("durable-fresh-failed")]
    [InlineData("durable-processing-online-error")]
    [InlineData("durable-processing-error-unknown")]
    [InlineData("durable-processing-rollback")]
    [InlineData("durable-staged")]
    [InlineData("durable-unseeded")]
    [InlineData("durable-unseeded-repoint")]
    [InlineData("durable-unseeded-config-mismatch")]
    [InlineData("durable-unseeded-rejected")]
    [InlineData("durable-current")]
    [InlineData("durable-current-repoint")]
    [InlineData("durable-current-rejected")]
    [InlineData("durable-rebind-repoint")]
    [InlineData("endpoint-before-probe")]
    [InlineData("endpoint-during-probe")]
    [InlineData("endpoint-restored")]
    [InlineData("endpoint-restored-status")]
    [InlineData("mixed-page")]
    [InlineData("invalid-pending-time")]
    [InlineData("invalid-active-time")]
    [InlineData("settle-during-initial")]
    [InlineData("settle-during-incremental")]
    [InlineData("grant-initial")]
    [InlineData("grant-incremental")]
    [InlineData("qualified-octo-id")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_SeededExternalPrint_OnlyExactHistorySettlesDespiteCompetingSync(string order)
    {
        await using AppDbContext db = CreateContext();
        bool repoint = order.StartsWith("repointed", StringComparison.Ordinal);
        bool durable = order.StartsWith("durable-", StringComparison.Ordinal);
        bool currentLegacy = order.StartsWith("durable-current", StringComparison.Ordinal);
        bool unseeded = currentLegacy || order.StartsWith("durable-unseeded", StringComparison.Ordinal);
        bool octo = durable || repoint || order is "reused-id" or "upgrade-hash" or "qualified-octo-id" || order.StartsWith("pending-", StringComparison.Ordinal);
        bool epoch = order is "epoch" or "upgrade-epoch";
        Guid printerId = (await SeedCalibrationArtifactOnlyAsync(db, octo ? PrinterBackend.OctoPrint : null)).PrinterId;
        const string file = "external.gcode";
        string uid = octo ? file : "uid-7";
        (await CreateCompletionService(db).EnsureExternalPrintJobExistsAsync(printerId, file)).Should().BeTrue();
        PrintJob job = await db.PrintJobs.SingleAsync();
        var clock = new ManualTimeProvider();
        DateTimeOffset now = epoch || octo ? clock.GetUtcNow() : DateTimeOffset.UtcNow;
        DateTime started = now.UtcDateTime.AddHours(-1);
        job.ActualStartTime = epoch ? DateTime.UnixEpoch : started;
        job.SourcePrinterId = printerId;
        if (order == "durable-processing-copy")
        {
            job.Copies = 2;
        }

        if (!unseeded)
        {
            job.WasSeededFromHistory = true;
            job.ExternalJobId = order == "qualified-octo-id" ? $"{uid}@{new DateTimeOffset(started).ToUnixTimeSeconds()}" : uid;
        }

        await db.SaveChangesAsync();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Resume, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repoint || order is "active-sync" or "full-sync" or "startless-sync" or "pruned" or "reused-id" or "upgrade-applied" or "upgrade-paused"
                or "grant-initial" or "grant-incremental" or "epoch" or "upgrade-epoch" or "applied-only" or "applied-newest"
                or "negative-start" or "negative-start-sync" or "upgrade-hash"
                ? BackendControlOutcome.Accepted() : BackendControlOutcome.Unknown("Lost response"));
        var history = new HistoryJob
        {
            JobId = uid,
            Filename = file,
            Status = "cancelled",
            StartTime = new DateTimeOffset(started).ToUnixTimeSeconds(),
            EndTime = now.ToUnixTimeSeconds(),
        };
        printers.Setup(p => p.GetHistoryListAsync(printerId, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse
            {
                Count = 2,
                Jobs = [history, new HistoryJob { JobId = "other", Filename = "other.gcode", Status = "completed",
                    StartTime = history.StartTime - 3600, EndTime = history.StartTime - 120 }],
            });
        printers.Setup(p => p.GetStatusDtoAsync(printerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(printerId, true, order == "expired" ? "printing" : "idle"));
        printers.Setup(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>())).ReturnsAsync(history);
        var race = new AbortRaceInterceptor();
        OperatorPrintControlService controls = CreateOperatorControls(printerId, printers.Object, clock,
            race: order == "orphan-first" ? new OrphanRaceInterceptor(race) : null);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db, controls: controls);
        if (order == "qualified-octo-id")
        {
            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
            (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).BackendJobId.Should().BeNull();
            await ReconcileControlCommandsAsync(printers.Object);
            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            printers.Verify(p => p.GetHistoryJobAsync(printerId, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
            (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
            return;
        }

        if (order == "orphan-first")
        {
            race.BeforeOrphanCommit = async () =>
            {
                await using AppDbContext orphan = CreateContext();
                (await CreateCompletionService(orphan).SyncOrphanedPrintingJobsAsync(
                    id => FreshPrinterSnapshot(id, "idle"), "test")).Should().Be(1);
            };
            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
            race.BeforeOrphanCommit.Should().BeNull();
            await using AppDbContext result = CreateContext();
            (await result.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Completed);
            (await result.PrinterDispatchStates.AnyAsync(s => s.ActiveDispatchAttemptId != null)).Should().BeFalse();
            (await result.QueueDispatchAttempts.AnyAsync()).Should().BeFalse();
            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        if (!order.StartsWith("unleased-orphan", StringComparison.Ordinal))
        {
            if (order == "upgrade-paused" || durable)
            {
                if (!currentLegacy)
                {
                    printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(BackendControlOutcome.Accepted());
                    (await controls.ExecuteAsync(controller.User, printerId, BackendControlOperation.Pause, default)).Accepted.Should().BeTrue();
                }

                if (durable)
                {
                    await CheckDurableUpgradeAsync();
                    return;
                }

                await UpgradeAsync();
            }
            else
            {
                (await controls.ExecuteAsync(controller.User, printerId, BackendControlOperation.Resume, default)).Accepted.Should().BeTrue();
            }
        }

        async Task CheckDurableUpgradeAsync()
        {
            bool processing = order.StartsWith("durable-processing", StringComparison.Ordinal);
            bool repointed = order.EndsWith("-repoint", StringComparison.Ordinal);
            bool configMismatch = order.EndsWith("-config-mismatch", StringComparison.Ordinal);
            bool rejected = order.EndsWith("-rejected", StringComparison.Ordinal);
            await using AppDbContext before = CreateContext();
            PrintJob active = await before.PrintJobs.SingleAsync();
            active.Status.Should().Be(currentLegacy ? PrintJobStatus.Printing : PrintJobStatus.Paused);
            async Task QueueAsync() => await SeedLegacyControlAsync(CreateManagementService(before, printers.Object), active, abort: true);
            if (order == "durable-staged")
            {
                race.BeforeHistoryLoad = QueueAsync;
                await using AppDbContext staged = CreateContext(race);
                await CreateManagementService(staged, printers.Object).SeedHistoryFromPrintersAsync();
                race.BeforeHistoryLoad.Should().BeNull();
                (await staged.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Paused);
                (await staged.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == "other")).Status.Should().Be(PrintJobStatus.Completed);
            }
            else
            {
                await QueueAsync();
            }

            if (processing)
            {
                printers.Setup(p => p.ExecuteQueuedAbortAsync(printerId, It.IsAny<long>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(BackendControlOutcome.Unknown("Lost response"));
                await ProcessControlCommandsAsync(printers.Object);
                QueueDispatchOutbox sent = await before.QueueDispatchOutbox.AsNoTracking()
                    .SingleAsync(c => c.EventType == BackendControlCommandConsumerService.EventType);
                sent.Status.Should().Be(QueueOutboxEventStatus.Processing);
                await before.QueueDispatchOutbox.Where(c => c.Id == sent.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastAttemptedAtUtc, DateTime.UtcNow.AddHours(-1)));
            }

            if (configMismatch)
            {
                await before.Printers.ExecuteUpdateAsync(s => s.SetProperty(p => p.ConfigurationRevision, p => p.ConfigurationRevision + 1));
            }

            if (!currentLegacy)
            {
                // Down to the actual pre-fingerprint schema with the outstanding command in place.
                await UpgradeAsync();
            }

            QueueDispatchAttempt attempt = await before.QueueDispatchAttempts.AsNoTracking().SingleAsync();
            attempt.PrinterEndpointHashAtClaim.Should().BeNull();
            attempt.BackendJobId.Should().Be(unseeded ? null : uid);
            attempt.StartPathKind.Should().Be(currentLegacy ? "LegacyControlOwnership" : "ExternalControlOwnership");
            Printer printer = await before.Printers.SingleAsync();
            long revision = printer.Revision;
            if (order.StartsWith("durable-fresh-", StringComparison.Ordinal))
            {
                printer.Name += " renamed";
                await before.SaveChangesAsync();
                printer.ConfigurationRevision.Should().Be(attempt.PrinterConfigRevision);
                printer.Revision.Should().BeGreaterThan(revision);
                await ProcessControlCommandsAsync(printers.Object);
                (await before.QueueDispatchOutbox.AsNoTracking().SingleAsync(c => c.EventType == BackendControlCommandConsumerService.EventType))
                    .FailureCode.Should().Be("abort_not_sent");
                history.Status = order["durable-fresh-".Length..];
                await controls.ExecuteAsync(controller.User, printerId, BackendControlOperation.Abort, default);
                (await before.QueueDispatchOutbox.Where(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                        c.Status == QueueOutboxEventStatus.Processing)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastAttemptedAtUtc, DateTime.UnixEpoch))).Should().Be(1);
                await ReconcileControlCommandsAsync(printers.Object);
                printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
                printers.Verify(p => p.ExecuteQueuedAbortAsync(printerId, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Never);
                printers.Verify(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>()), Times.Once);
                (await before.PrintJobs.AsNoTracking().SingleAsync()).Status.Should()
                    .Be(history.Status == "completed" ? PrintJobStatus.Completed : PrintJobStatus.Failed);
                (await before.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
                return;
            }

            async Task ChangeEndpointAsync()
            {
                printer.BackendPort++;
                await before.SaveChangesAsync();
            }

            if (repointed)
            {
                await ChangeEndpointAsync();
                if (order == "durable-rebind-repoint")
                {
                    printers.Setup(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(BackendControlOutcome.Rejected("control_rejected", "Rejected"));
                    (await controls.ExecuteAsync(controller.User, printerId, BackendControlOperation.Abort, default)).Accepted.Should().BeFalse();
                    (await before.QueueDispatchAttempts.AsNoTracking().SingleAsync()).PrinterEndpointHashAtClaim.Should().NotBeNull();
                }
            }
            else if (order == "durable-processing-reuse")
            {
                history.StartTime += 60;
            }
            else if (order is "durable-processing-active" or "durable-processing-online-error" or "durable-processing-error-unknown")
            {
                printers.Setup(p => p.GetStatusDtoAsync(printerId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new PrinterStatusDto(printerId, true, order == "durable-processing-active" ? "printing" : "error"));
                if (order == "durable-processing-error-unknown")
                {
                    history.Status = "indeterminate";
                    await before.QueueDispatchOutbox.Where(c => c.EventType == BackendControlCommandConsumerService.EventType)
                        .ExecuteUpdateAsync(s => s.SetProperty(c => c.CreatedAtUtc, DateTime.UtcNow.AddDays(-2)));
                }
            }
            else if (order is "durable-processing-failed" or "durable-processing-error" or "durable-processing-completed")
            {
                history.Status = order["durable-processing-".Length..];
            }
            else if (order == "durable-processing-copy")
            {
                history.Status = "completed";
            }

            printers.Setup(p => p.ExecuteQueuedAbortAsync(printerId, revision, It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    if (rejected)
                    {
                        return BackendControlOutcome.Rejected("control_unsupported", "Rejected before delivery.");
                    }

                    if (order == "durable-during-lookup")
                    {
                        await ChangeEndpointAsync();
                        return BackendControlOutcome.Rejected("abort_not_sent", "Printer changed before delivery.");
                    }

                    if (order == "durable-during-send")
                    {
                        await ChangeEndpointAsync();
                    }

                    return BackendControlOutcome.Accepted();
                });
            if (order is "durable-processing-reuse" or "durable-pending")
            {
                await SyncAsync();
                (await before.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Paused);
            }

            if (order == "durable-processing-rollback")
            {
                history.Status = "completed";
                await before.Database.ExecuteSqlRawAsync("""
                    CREATE TRIGGER fail_terminal BEFORE UPDATE ON PrintJobs
                    BEGIN SELECT RAISE(ABORT, 'terminal write rejected'); END;
                    """);
                // The failed settlement is logged and isolated rather than escaping the scan.
                await ReconcileControlCommandsAsync(printers.Object);
                await before.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_terminal");
                (await before.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Paused);
                var pending = await before.QueueDispatchOutbox.AsNoTracking().SingleAsync(c => c.EventType == BackendControlCommandConsumerService.EventType);
                pending.Status.Should().Be(QueueOutboxEventStatus.Processing);
                (await before.PrinterDispatchStates.AsNoTracking().SingleAsync()).PhysicalControlCommandId.Should().Be(pending.Id);
                (await before.QueueDispatchOutbox.AnyAsync(c => c.FailureCode == "control_not_applied")).Should().BeFalse();
            }

            await ReconcileControlCommandsAsync(printers.Object);
            await ProcessControlCommandsAsync(printers.Object);
            await using AppDbContext after = CreateContext();
            QueueDispatchOutbox receipt = await after.QueueDispatchOutbox.SingleAsync(c => c.EventType == BackendControlCommandConsumerService.EventType);
            bool skipped = !processing && (repointed || configMismatch);
            bool unsent = skipped || order == "durable-during-lookup";
            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()),
                order == "durable-rebind-repoint" ? Times.Once : Times.Never);
            printers.Verify(p => p.ExecuteQueuedAbortAsync(printerId, It.IsAny<long>(), It.IsAny<CancellationToken>()),
                skipped ? Times.Never : Times.Once);
            int probes = order == "durable-processing-rollback" ? 2 : processing && !repointed ? 1 : 0;
            printers.Verify(p => p.GetStatusDtoAsync(printerId, It.IsAny<CancellationToken>()), Times.Exactly(probes));
            printers.Verify(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>()),
                Times.Exactly(order == "durable-processing-active" ? 0 : probes));
            if (order == "durable-processing-error-unknown")
            {
                receipt.FailureCode.Should().Be("manual_control_reconciliation_required");
                await after.QueueDispatchOutbox.Where(c => c.Id == receipt.Id)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.CompletedAtUtc, DateTime.UtcNow.AddDays(-90)));
                await using ServiceProvider scopes = new ServiceCollection()
                    .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString)).BuildServiceProvider();
                using var retention = new QueueRetentionPruneService(scopes.GetRequiredService<IServiceScopeFactory>(),
                    Options.Create(new QueueRetentionSettings()), NullLogger<QueueRetentionPruneService>.Instance);
                await retention.RunOnceAsync(default);
                (await after.QueueDispatchOutbox.AnyAsync(c => c.Id == receipt.Id)).Should().BeTrue();
                history.Status = "cancelled";
                await SyncAsync();
                (await after.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Paused);
                (await after.PrinterDispatchStates.SingleAsync()).PhysicalControlCommandId.Should().Be(receipt.Id);
                return;
            }

            if (history.Status is "failed" or "error" or "completed")
            {
                receipt.FailureCode.Should().Be("control_not_applied");
                PrintJob terminal = await after.PrintJobs.SingleAsync(j => j.Id == job.Id);
                (await after.JobStateHistories.AnyAsync(h => h.RetiredPrinterId == printerId)).Should().Be(terminal.Copies > 1);
                (await after.QueueDispatchOutbox.AnyAsync(c => c.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().BeFalse();
                PrintJobStatus expected = terminal.Copies > 1 ? PrintJobStatus.Queued :
                    history.Status == "completed" ? PrintJobStatus.Completed : PrintJobStatus.Failed;
                terminal.Status.Should().Be(expected);
                terminal.CompletedCopies.Should().Be(history.Status == "completed" ? 1 : 0);
                PrinterDispatchState released = await after.PrinterDispatchStates.SingleAsync();
                released.ActiveDispatchAttemptId.Should().BeNull();
                released.PhysicalControlCommandId.Should().BeNull();
                (await after.QueueDispatchOutbox.CountAsync(
                    c => c.AttemptId == attempt.Id && c.FailureCode == "control_not_applied" &&
                        c.EventType == QueueLifecycleEventWriter.EventTypeControlRejected))
                    .Should().Be(1);
                await SyncAsync();
                if (terminal.Copies > 1)
                {
                    await SyncAsync();
                    PrintJob remaining = await after.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
                    remaining.Status.Should().Be(PrintJobStatus.Queued);
                    remaining.CompletedCopies.Should().Be(1);
                    remaining.Copies.Should().Be(2);
                    remaining.ActiveExternalPrinterId.Should().BeNull();
                    (await after.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCopyCompleted))
                        .Should().Be(1);
                    (await after.PrintJobs.CountAsync(j => j.ExternalJobId == uid)).Should().Be(0);
                    history.StartTime += 60;
                    await SyncAsync();
                    (await after.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == uid)).Id.Should().NotBe(job.Id);
                }

                (await after.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(expected);
                return;
            }

            bool unknown = order is "durable-processing-reuse" or "durable-processing-active";
            if (unsent || repointed || unknown || rejected || order == "durable-during-send")
            {
                receipt.Status.Should().Be(unknown ? QueueOutboxEventStatus.Processing : QueueOutboxEventStatus.DeadLettered);
                receipt.FailureCode.Should().Be(unsent ? "abort_not_sent" : rejected ? "control_unsupported" :
                    unknown ? "backend_control_unknown" : "manual_control_reconciliation_required");
                (await after.PrintJobs.SingleAsync(j => j.Id == job.Id)).Status.Should().Be(active.Status);
                PrinterDispatchState state = await after.PrinterDispatchStates.SingleAsync();
                state.ActiveDispatchAttemptId.Should().Be(attempt.Id);
                state.PhysicalControlCommandId.Should().Be(unsent || rejected ? null : receipt.Id);
                (await after.JobStateHistories.AnyAsync(h => h.RetiredPrinterId == printerId)).Should().BeFalse();
                if (unsent || rejected)
                {
                    await using AppDbContext callback = CreateContext();
                    var completion = CreateCompletionService(callback);
                    (await completion.SyncOrphanedPrintingJobsAsync(id => FreshPrinterSnapshot(id, "idle"), "test"))
                        .Should().Be(currentLegacy && rejected ? 1 : 0);
                    (await completion.MarkCurrentJobAsCompletedAsync(printerId, "complete", new(file)))
                        .Should().Be(!currentLegacy && rejected);
                    await using AppDbContext result = CreateContext();
                    if (order == "durable-pending-repoint")
                    {
                        history.Status = "completed";
                        await SyncAsync();
                    }

                    PrintJob retained = await result.PrintJobs.SingleAsync(j => j.Id == job.Id);
                    retained.CompletedCopies.Should().Be(rejected ? 1 : 0);
                    retained.Status.Should().Be(rejected ? PrintJobStatus.Completed : active.Status);
                    (await result.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(rejected ? null : attempt.Id);
                    if (configMismatch)
                    {
                        var recovery = new DispatchRecoveryService(result, new DbOutboxSequenceAllocator(),
                            Options.Create(new DispatchEscalationOptions()), clock, NullLogger<DispatchRecoveryService>.Instance);
                        DispatchRecoveryResult offered = await recovery.GetReconciliationAsync(printerId, true, default);
                        using var body = JsonDocument.Parse(offered.BodyJson);
                        body.RootElement.GetProperty("hasIndeterminateClaim").GetBoolean().Should().BeFalse();
                        body.RootElement.GetProperty("requiresOriginalPrinterCheck").GetBoolean().Should().BeTrue();
                        var request = new DispatchRecoveryRequest
                        {
                            DispatchAttemptId = attempt.Id,
                            ClaimRevision = body.RootElement.GetProperty("claimRevision").GetInt64(),
                            PhysicalCheckConfirmed = true,
                            OriginalPrinterCheckConfirmed = true,
                            SenderIsolationConfirmed = true,
                        };
                        DispatchRecoveryResult stale = await recovery.RecoverAsync(printerId, "operator-1", state.Revision + 1,
                            RevisionETag.EncodeQuoted(state.Revision + 1), "disconnected-stale", request, null, default);
                        stale.StatusCode.Should().Be(412);
                        (await result.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attempt.Id);
                        DispatchRecoveryResult recovered = await recovery.RecoverAsync(printerId, "operator-1", state.Revision,
                            RevisionETag.EncodeQuoted(state.Revision), "disconnected-owner", request, null, default);
                        recovered.StatusCode.Should().Be(200, recovered.BodyJson);
                        (await result.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
                        await SyncAsync();
                        PrintJob recoveredJob = await result.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id);
                        recoveredJob.Status.Should().Be(PrintJobStatus.Queued);
                        recoveredJob.BlockedReasonCode.Should().Be(JobBlockedReasonCode.OperatorRecoveryRequired);
                        recoveredJob.CompletedCopies.Should().Be(0);
                    }
                }

                return;
            }

            receipt.Status.Should().Be(QueueOutboxEventStatus.Published);
            (await after.PrintJobs.SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Queued);
            if (unseeded)
            {
                (await after.JobStateHistories.SingleAsync(h => h.RetiredPrinterId == printerId)).RetiredBackendJobId.Should().BeNull();
                return;
            }

            await SyncAsync();
            (await after.PrintJobs.AnyAsync(j => j.ExternalJobId == uid)).Should().BeFalse();
            JobStateHistory marker = await after.JobStateHistories.SingleAsync(h => h.RetiredPrinterId == printerId);
            marker.RetiredEndpointHash.Should().BeNull();
            marker.RetiredLegacyPrinterRevision.Should().Be(revision);
            await ChangeEndpointAsync();
            history.Status = "completed";
            await SyncAsync();
            (await after.PrintJobs.SingleAsync(j => j.ExternalJobId == uid)).Status.Should().Be(PrintJobStatus.Completed);
        }

        async Task UpgradeAsync()
        {
            await using AppDbContext upgrade = CreateContext();
            DateTime? appliedAbort = await upgrade.JobStateHistories.Where(h => h.RetiredPrinterId == printerId)
                .MaxAsync(h => (DateTime?)h.TransitionedAtUtc);
            IMigrator migrator = upgrade.GetService<IMigrator>();
            await migrator.MigrateAsync(order == "upgrade-applied"
                ? "20261217224328_AddToolheadCurrentSpoolSource"
                : "20261210060127_PersistCatalogUpdateKeptValues");
            if (order == "upgrade-applied")
            {
                // Later migrations may follow; the abort-identity upgrade must come first.
                (await upgrade.Database.GetPendingMigrationsAsync()).Take(3).Should().Equal(
                    "20261218003900_PreserveAbortedPrintIdentity",
                    "20261218003930_RetainAppliedAbortForBedClearance",
                    "20261218004000_ScopeAbortedHistoryToEndpoint");
            }

            if (order is "upgrade-applied" or "upgrade-epoch")
            {
                // The previous version retained this unique key on a requeued external job.
                await upgrade.Database.ExecuteSqlInterpolatedAsync($"UPDATE PrintJobs SET ExternalJobId = {uid} WHERE Id = {job.Id}");
            }

            AutoDispatchState gate = order == "upgrade-epoch" ? AutoDispatchState.Dismissed : AutoDispatchState.Ready;
            await upgrade.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE PrinterDispatchStates SET BedPreConfirmed = 1, AutoDispatchState = {(int)gate} WHERE PrinterId = {printerId}");
            await migrator.MigrateAsync();
            (await upgrade.Database.SqlQueryRaw<string>("""
                SELECT name AS Value FROM pragma_index_list('PrintJobs')
                WHERE name LIKE 'IX_PrintJobs_Idempotency_%' AND "unique" = 1 AND partial = 1
                """).ToListAsync()).Should().BeEquivalentTo(
                    "IX_PrintJobs_Idempotency_Calibration", "IX_PrintJobs_Idempotency_Request");
            (await upgrade.Database.SqlQueryRaw<string>("""
                SELECT name AS Value FROM pragma_index_info('IX_QueueDispatchOutbox_AttemptId_EventType') ORDER BY seqno
                """).ToListAsync()).Should().Equal("AttemptId", "EventType");
            if (appliedAbort.HasValue)
            {
                JobStateHistory marker = await upgrade.JobStateHistories.AsNoTracking().SingleAsync(h => h.RetiredPrinterId == printerId);
                marker.RetiredEndpointHash.Should().BeNull();
                marker.RetiredLegacyPrinterRevision.Should().Be((await upgrade.Printers.AsNoTracking().SingleAsync()).Revision);
            }

            PrinterDispatchState upgraded = await upgrade.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == printerId);
            upgraded.LastBedClearInvalidationAtUtc.Should().Be(appliedAbort);
            upgraded.BedPreConfirmed.Should().Be(!appliedAbort.HasValue);
            upgraded.AutoDispatchState.Should().Be(appliedAbort.HasValue && gate == AutoDispatchState.Ready ? AutoDispatchState.None : gate);
        }

        if (order is "applied-only" or "applied-newest")
        {
            PrinterServiceState? state = await db.PrinterServiceStates.SingleOrDefaultAsync();
            if (state is null)
            {
                state = new PrinterServiceState { PrinterId = printerId };
                db.PrinterServiceStates.Add(state);
            }

            if (order == "applied-only")
            {
                printers.Setup(p => p.GetHistoryListAsync(printerId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [history] });
            }
            else
            {
                state.LastHistorySeedUtc = started.AddHours(-2);
            }

            await db.SaveChangesAsync();
            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
            await using AppDbContext sync = CreateContext();
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
            (await sync.PrintJobs.AnyAsync(j => j.ExternalJobId == uid)).Should().BeFalse();
            (await sync.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should()
                .Be(DateTimeOffset.FromUnixTimeSeconds((long)history.StartTime).UtcDateTime);
            return;
        }

        if (repoint)
        {
            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
            async Task RepointAsync()
            {
                await using AppDbContext edit = CreateContext();
                Printer target = await edit.Printers.SingleAsync();
                string original = target.ServerUrl;
                target.ServerUrl = "http://replacement.invalid";
                await edit.SaveChangesAsync();
                if (order == "repointed-restored")
                {
                    target.ServerUrl = original;
                    await edit.SaveChangesAsync();
                }
            }

            if (!await db.PrinterServiceStates.AnyAsync())
            {
                db.PrinterServiceStates.Add(new PrinterServiceState { PrinterId = printerId });
                await db.SaveChangesAsync();
            }

            if (order != "repointed")
            {
                race.BeforeHistoryProtection = RepointAsync;
                await using AppDbContext stale = CreateContext(race);
                await CreateManagementService(stale, printers.Object).SeedHistoryFromPrintersAsync();
                race.BeforeHistoryProtection.Should().BeNull();
                (await stale.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().BeNull();
                (await stale.PrintJobs.AsNoTracking().SingleAsync()).Id.Should().Be(job.Id);
            }
            else
            {
                await RepointAsync();
            }

            history.Status = "Completed";
            await using AppDbContext current = CreateContext();
            await CreateManagementService(current, printers.Object).SeedHistoryFromPrintersAsync();
            (await current.PrintJobs.SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Queued);
            if (order == "repointed-restored")
            {
                (await current.PrintJobs.AnyAsync(j => j.ExternalJobId == uid)).Should().BeFalse();
            }
            else
            {
                (await current.PrintJobs.SingleAsync(j => j.ExternalJobId == uid)).Status.Should().Be(PrintJobStatus.Completed);
            }

            (await current.PrinterServiceStates.SingleAsync()).LastHistorySeedUtc.Should()
                .Be(DateTimeOffset.FromUnixTimeSeconds((long)history.StartTime).UtcDateTime);
            return;
        }

        if (epoch || order is "pruned" or "reused-id" or "upgrade-applied" or "upgrade-paused" or "startless" or "negative-start" or "upgrade-hash")
        {
            bool startless = order == "startless";
            if (startless || order == "negative-start")
            {
                history.StartTime = startless ? 0 : -1;
            }

            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(startless ? 503 : 200);
            if (startless)
            {
                clock.Advance(TimeSpan.FromMinutes(6));
                await RecoverAsync();
            }
            else if (order is "upgrade-applied" or "upgrade-epoch")
            {
                await UpgradeAsync();
            }
            else if (order == "upgrade-hash")
            {
                await using AppDbContext upgrade = CreateContext();
                IMigrator migrator = upgrade.GetService<IMigrator>();
                await migrator.MigrateAsync("20261218003930_RetainAppliedAbortForBedClearance");
                await migrator.MigrateAsync();
                string? claim = (await upgrade.QueueDispatchAttempts.AsNoTracking().SingleAsync()).PrinterEndpointHashAtClaim;
                claim.Should().MatchRegex("^[0-9A-F]{64}$");
                JobStateHistory marker = await upgrade.JobStateHistories.SingleAsync(h => h.RetiredPrinterId == printerId);
                marker.RetiredEndpointHash.Should().Be(claim);
                marker.RetiredLegacyPrinterRevision.Should().BeNull();
                (await upgrade.Printers.SingleAsync()).NozzleDiameter = 0.6;
                await upgrade.SaveChangesAsync();
            }

            await using AppDbContext accepted = CreateContext();
            Guid applied = (await accepted.QueueDispatchAttempts.SingleAsync()).Id;
            await AssertAbortedOnceAsync(accepted, job.Id, applied);
            if (order != "reused-id")
            {
                await using ServiceProvider services = new ServiceCollection()
                    .AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString)).BuildServiceProvider();
                using var retention = new QueueRetentionPruneService(services.GetRequiredService<IServiceScopeFactory>(),
                    Options.Create(new QueueRetentionSettings()), NullLogger<QueueRetentionPruneService>.Instance, clock);
                clock.Advance(TimeSpan.FromDays(400));
                await retention.RunOnceAsync(default);
                (await accepted.QueueDispatchAttempts.AnyAsync(a => a.Id == applied)).Should().BeFalse();
                (await accepted.QueueDispatchOutbox.AnyAsync(c => c.AttemptId == applied &&
                    c.EventType == BackendControlCommandConsumerService.ObservationEventType)).Should().BeFalse();
                (await accepted.QueueOperationAudits.AnyAsync(a => a.DispatchAttemptId == applied)).Should().BeFalse();
            }
            else
            {
                history.StartTime = history.EndTime!.Value + 60;
                history.EndTime = history.StartTime + 120;
                history.Status = "Completed";
            }

            await SyncAsync();
            (await accepted.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Queued);
            var imported = await accepted.PrintJobs.AsNoTracking().Where(j => j.Id != job.Id && j.ExternalJobId == uid).ToListAsync();
            if (order != "reused-id")
            {
                imported.Should().BeEmpty();
                if (order is "upgrade-applied" or "upgrade-hash")
                {
                    (await accepted.Printers.SingleAsync()).BackendPort++;
                    await accepted.SaveChangesAsync();
                    history.Status = "completed";
                    await SyncAsync();
                    (await accepted.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == uid)).Status.Should().Be(PrintJobStatus.Completed);
                }
                else if (startless || epoch || order == "negative-start")
                {
                    history.StartTime = history.EndTime!.Value + 60;
                    history.Status = "completed";
                    history.EndTime = history.StartTime + 120;
                    await SyncAsync();
                    (await accepted.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == uid)).Status.Should().Be(PrintJobStatus.Completed);
                }
            }
            else
            {
                PrintJob next = imported.Should().ContainSingle().Which;
                next.Status.Should().Be(PrintJobStatus.Completed);
                next.ActualStartTime.Should().Be(DateTimeOffset.FromUnixTimeSeconds((long)history.StartTime).UtcDateTime);
            }

            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        if (order is "grant-initial" or "grant-incremental")
        {
            history.Status = "printing";
            history.EndTime = null;
            PrinterServiceState? state = await db.PrinterServiceStates.SingleOrDefaultAsync();
            if (state is null)
            {
                state = new PrinterServiceState { PrinterId = printerId };
                db.PrinterServiceStates.Add(state);
            }

            state.LastHistorySeedUtc = order == "grant-initial" ? null : job.ActualStartTime.Value.AddMinutes(-1);
            await db.SaveChangesAsync();
            bool blocked = false;
            race.BeforeWatermark = async () =>
            {
                // Try to enter the same SQLite writer slot as Abort at the last possible moment.
                await using AppDbContext writer = CreateContext();
                ((SqliteConnection)writer.Database.GetDbConnection()).DefaultTimeout = 1;
                try
                {
                    await using var transaction = await writer.Database.BeginTransactionAsync();
                    await transaction.RollbackAsync();
                }
                catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6)
                {
                    blocked = true;
                    return;
                }

                await controller.AbortPrintAsync(job.Id);
            };
            await using AppDbContext import = CreateContext(race);
            await CreateManagementService(import, printers.Object).SeedHistoryFromPrintersAsync();
            race.BeforeWatermark.Should().BeNull();
            blocked.Should().BeTrue("Abort must not release a verified ID before the watermark is written");
            race.GrantSerialized.Should().BeTrue();
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should()
                .Be(DateTimeOffset.FromUnixTimeSeconds((long)history.StartTime).UtcDateTime);
            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
            await using AppDbContext result = CreateContext();
            await AssertAbortedOnceAsync(result, job.Id, (await result.QueueDispatchAttempts.SingleAsync()).Id);
            return;
        }

        if (order is "active-sync" or "full-sync" or "startless-sync" or "negative-start-sync")
        {
            if (order is "startless-sync" or "negative-start-sync")
            {
                history.StartTime = order == "startless-sync" ? 0 : -1;
                race.WaitForNextHistoryItem = order == "negative-start-sync";
            }

            race.BeforeHistoryLoad = async () =>
            {
                (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
            };
            await using AppDbContext import = CreateContext(race);
            PrintJobManagementService manager = CreateManagementService(import, printers.Object);
            if (order == "active-sync")
            {
                await manager.SyncActiveExternalJobsFromPrintersAsync();
            }
            else
            {
                await manager.SeedHistoryFromPrintersAsync();
                (await import.PrintJobs.AsNoTracking().AnyAsync(j => j.ExternalJobId == "other")).Should().BeTrue();
            }

            race.BeforeHistoryLoad.Should().BeNull();
            await using AppDbContext result = CreateContext();
            await AssertAbortedOnceAsync(result, job.Id, (await result.QueueDispatchAttempts.SingleAsync()).Id);
            (await result.PrintJobs.AnyAsync(j => j.ExternalJobId == uid)).Should().BeFalse();
            return;
        }

        if (order == "orphan" || order.StartsWith("unleased-orphan", StringComparison.Ordinal))
        {
            race.BeforeOrphanCommit = async () =>
            {
                if (order != "unleased-orphan-repoint")
                {
                    (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
                }

                if (order.EndsWith("-repoint", StringComparison.Ordinal))
                {
                    await using AppDbContext change = CreateContext();
                    (await change.Printers.SingleAsync()).BackendPort++;
                    await change.SaveChangesAsync();
                }
            };
            await using AppDbContext orphan = CreateContext(new OrphanRaceInterceptor(race));
            (await CreateCompletionService(orphan).SyncOrphanedPrintingJobsAsync(
                id => FreshPrinterSnapshot(id, "idle"), "test")).Should().Be(0);
            race.BeforeOrphanCommit.Should().BeNull();
            if (order.EndsWith("-repoint", StringComparison.Ordinal))
            {
                PrintJob retained = await db.PrintJobs.AsNoTracking().SingleAsync();
                retained.Status.Should().Be(PrintJobStatus.Printing);
                retained.CompletedCopies.Should().Be(0);
                if (order == "unleased-orphan-claim-repoint")
                {
                    (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should()
                        .Be((await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).Id);
                }

                return;
            }
        }
        else
        {
            (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        }

        Guid attemptId = (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).Id;
        async Task RecoverAsync(CancellationToken ct = default)
        {
            await using ServiceProvider services = new ServiceCollection()
                .AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString))
                .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
                .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
                .AddSingleton(printers.Object)
                .BuildServiceProvider();
            using var worker = new BackendControlCommandConsumerService(
                services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance, clock,
                order == "history-late" ? Options.Create(new BackendTimeoutSettings { StatusPollTimeoutSeconds = 3 }) : null);
            await worker.RecoverStaleLeasesAsync(ct);
        }

        if (order is "status-timeout" or "history-timeout" or "history-shutdown" or "history-late")
        {
            using var caller = new CancellationTokenSource();
            clock.Advance(TimeSpan.FromMinutes(6));
            bool cancelled = false;
            var budget = order == "history-late" ? TimeSpan.FromSeconds(3) : DefaultBackendTimeoutValues.StatusPollTimeout;
            printers.Setup(p => p.GetStatusDtoAsync(printerId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid _, CancellationToken token) =>
                {
                    clock.Advance(order == "status-timeout" ? budget : budget - TimeSpan.FromSeconds(1));
                    cancelled = token.IsCancellationRequested;
                    return new PrinterStatusDto(printerId, true, "idle");
                });
            var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var delayed = new TaskCompletionSource<HistoryJob>(TaskCreationOptions.RunContinuationsAsynchronously);
            printers.Setup(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>()))
                .Returns(async (Guid _, string _, CancellationToken token) =>
                {
                    if (order == "history-late")
                    {
                        entered.SetResult(token);
                        return await delayed.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    }

                    if (order == "history-shutdown")
                    {
                        caller.Cancel();
                    }

                    clock.Advance(TimeSpan.FromSeconds(1));
                    cancelled = token.IsCancellationRequested;
                    token.ThrowIfCancellationRequested();
                    return history;
                });
            if (order == "history-late")
            {
                Task scan = RecoverAsync();
                try
                {
                    CancellationToken token = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    token.IsCancellationRequested.Should().BeFalse();
                    clock.Advance(TimeSpan.FromSeconds(1));
                    await scan.WaitAsync(TimeSpan.FromSeconds(5));
                    cancelled = token.IsCancellationRequested;
                }
                finally
                {
                    delayed.SetResult(history);
                }
            }
            else if (order == "history-shutdown")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RecoverAsync(caller.Token));
            }
            else
            {
                await RecoverAsync(caller.Token);
            }

            cancelled.Should().BeTrue();
            printers.Verify(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>()),
                order == "status-timeout" ? Times.Never : Times.Once);
            await using AppDbContext retained = CreateContext();
            (await retained.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
            (await retained.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            var observation = await retained.QueueDispatchOutbox.SingleAsync(o => o.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                o.Status == QueueOutboxEventStatus.Processing);
            observation.FailureCode.Should().Be("backend_control_unknown");
            if (order != "history-shutdown")
            {
                observation.LastAttemptedAtUtc.Should().Be(clock.GetUtcNow().UtcDateTime);
                observation.LastError.Should().Be("Backend control probe timed out.");
            }

            clock.Advance(TimeSpan.FromMinutes(6));
            printers.Setup(p => p.GetStatusDtoAsync(printerId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PrinterStatusDto(printerId, true, "idle"));
            printers.Setup(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>())).ReturnsAsync(history);
            await RecoverAsync();
            await using AppDbContext final = CreateContext();
            await AssertAbortedOnceAsync(final, job.Id, attemptId);
            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        if (octo)
        {
            bool same = order == "pending-same-second";
            history.StartTime = same ? history.StartTime + 0.5 : order == "pending-reuse-unknown" ? 0 : history.StartTime + 900;
            history.Status = order switch
            {
                "pending-reuse-failed" => "failed",
                "pending-reuse-cancelled" => "cancelled",
                _ => "completed",
            };
            clock.Advance(TimeSpan.FromMinutes(6));
            await RecoverAsync();
            printers.Verify(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>()), Times.Once);
            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            await using AppDbContext result = CreateContext();
            PrintJob current = await result.PrintJobs.SingleAsync();
            current.Status.Should().Be(same ? PrintJobStatus.Completed : PrintJobStatus.Printing);
            current.CompletedCopies.Should().Be(same ? 1 : 0);
            (await result.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(same ? null : attemptId);
            return;
        }

        if (order is "endpoint-before-probe" or "endpoint-during-probe" or "endpoint-restored" or "endpoint-restored-status")
        {
            async Task ChangePortAsync(int delta)
            {
                await using AppDbContext endpoint = CreateContext();
                (await endpoint.Printers.SingleAsync()).BackendPort += delta;
                await endpoint.SaveChangesAsync();
            }

            if (order == "endpoint-before-probe")
            {
                await ChangePortAsync(1);
            }
            else if (order == "endpoint-restored-status")
            {
                printers.Setup(p => p.GetStatusDtoAsync(printerId, It.IsAny<CancellationToken>())).Returns(async () =>
                {
                    await ChangePortAsync(1);
                    await ChangePortAsync(-1);
                    return new PrinterStatusDto(printerId, true, "idle");
                });
            }
            else
            {
                printers.Setup(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>())).Returns(async () =>
                {
                    await ChangePortAsync(1);
                    if (order == "endpoint-restored")
                    {
                        await ChangePortAsync(-1);
                    }

                    return history;
                });
            }

            clock.Advance(TimeSpan.FromMinutes(6));
            await RecoverAsync();
            (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            printers.Verify(p => p.GetHistoryJobAsync(printerId, uid, It.IsAny<CancellationToken>()),
                order is "endpoint-before-probe" or "endpoint-restored-status" ? Times.Never : Times.Once);
            printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        if (order is "mixed-page" or "invalid-pending-time" or "invalid-active-time" or "settle-during-initial" or "settle-during-incremental")
        {
            if (!await db.PrinterServiceStates.AnyAsync(s => s.PrinterId == printerId))
            {
                db.PrinterServiceStates.Add(new PrinterServiceState { PrinterId = printerId });
                await db.SaveChangesAsync();
            }

            if (order == "settle-during-incremental")
            {
                (await db.PrinterServiceStates.SingleAsync()).LastHistorySeedUtc = job.ActualStartTime;
                await db.SaveChangesAsync();
            }

            var later = new HistoryJob
            {
                JobId = uid,
                Filename = file,
                StartTime = history.StartTime + 900,
                Status = "completed",
            };
            var newer = new HistoryJob
            {
                JobId = "other",
                Filename = "other.gcode",
                StartTime = later.StartTime + 120,
                Status = "completed",
            };
            printers.Setup(p => p.GetHistoryListAsync(printerId, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HistoryListResponse { Count = 2, Jobs = [later, newer] });
            if (order == "invalid-active-time")
            {
                later.StartTime = DateTimeOffset.MaxValue.ToUnixTimeSeconds() + 1;
                newer.Status = "printing";
                await using AppDbContext active = CreateContext();
                await CreateManagementService(active, printers.Object).SyncActiveExternalJobsFromPrintersAsync();
                printers.Verify(p => p.GetHistoryListAsync(printerId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
                (await active.PrintJobs.AsNoTracking().AnyAsync(j => j.ExternalJobId == "other" && j.Status == PrintJobStatus.Printing))
                    .Should().BeTrue();
                (await active.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Printing);
                return;
            }

            clock.Advance(TimeSpan.FromMinutes(6));
            if (order == "invalid-pending-time")
            {
                later.StartTime = DateTimeOffset.MaxValue.ToUnixTimeSeconds() + 1;
            }
            else if (order != "mixed-page")
            {
                race.BeforeHistoryProtection = async () => await RecoverAsync();
            }

            await using (AppDbContext pending = CreateContext(race))
            {
                await CreateManagementService(pending, printers.Object).SeedHistoryFromPrintersAsync();
            }

            race.BeforeHistoryProtection.Should().BeNull();
            if (order is "mixed-page" or "invalid-pending-time")
            {
                (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().BeNull();
                (await db.PrintJobs.AsNoTracking().AnyAsync(j => j.ExternalJobId == "other")).Should().BeTrue();
                later.StartTime = history.StartTime + 900;
                await RecoverAsync();
            }

            await using AppDbContext settled = CreateContext();
            await CreateManagementService(settled, printers.Object).SeedHistoryFromPrintersAsync();
            (await settled.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Queued);
            (await settled.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == uid)).Status.Should().Be(PrintJobStatus.Completed);
            (await settled.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should()
                .Be(DateTimeOffset.FromUnixTimeSeconds((long)newer.StartTime).UtcDateTime);
            return;
        }

        await using (AppDbContext callback = CreateContext())
        {
            (await CreateCompletionService(callback).MarkCurrentJobAsFailedAsync(
                printerId, "cancelled", new(file) { IsCancellation = true })).Should().BeFalse();
        }

        async Task SyncAsync()
        {
            await using AppDbContext sync = CreateContext();
            PrintJobManagementService management = CreateManagementService(sync, printers.Object);
            await management.SyncActiveExternalJobsFromPrintersAsync();
            await management.SeedHistoryFromPrintersAsync();
            (await sync.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == "other")).Status.Should().Be(PrintJobStatus.Completed);
        }

        foreach (string cached in new[] { "cancelled", "idle" })
        {
            await using AppDbContext sync = CreateContext();
            (await CreateCompletionService(sync).SyncOrphanedPrintingJobsAsync(
                id => FreshPrinterSnapshot(id, cached), "test")).Should().Be(0);
        }

        await SyncAsync();
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Printing);
        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        using var consumer = new BackendControlCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance, clock);
        clock.Advance(order == "expired" ? TimeSpan.FromHours(25) : TimeSpan.FromSeconds(5));
        await consumer.RecoverStaleLeasesAsync(default);
        using var pruner = new QueueRetentionPruneService(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new QueueRetentionSettings()), NullLogger<QueueRetentionPruneService>.Instance, clock);
        if (order == "expired")
        {
            clock.Advance(TimeSpan.FromDays(15));
            await pruner.RunOnceAsync(default);
        }

        await SyncAsync();
        await using AppDbContext check = CreateContext();
        if (order == "expired")
        {
            (await CreateCompletionService(check).SyncOrphanedPrintingJobsAsync(
                id => FreshPrinterSnapshot(id, "idle"), "test")).Should().Be(0);
            (await check.PrintJobs.SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Printing);
            (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            (await CreateCompletionService(check).MarkCurrentJobAsCompletedAsync(printerId, "complete", new(file))).Should().BeTrue();
            await pruner.RunOnceAsync(default);
            (await check.QueueDispatchOutbox.AnyAsync(c => c.FailureCode == "manual_control_reconciliation_required")).Should().BeFalse();
            return;
        }

        await AssertAbortedOnceAsync(check, job.Id, attemptId);
        printers.Verify(p => p.ExecuteControlAsync(printerId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(p => p.GetHistoryJobAsync(printerId, "uid-7", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_NoProviderUid_DoesNotRelinkByFilenameAfterAcceptance()
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        var claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, null, "model.gcode")).Should().BeTrue();
        var original = await db.PrintJobs.AsNoTracking().SingleAsync();
        var history = new HistoryJob
        {
            JobId = "new-history-key",
            Filename = original.Name,
            StartTime = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds(),
            Status = "cancelled",
        };
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [history] });
        var controller = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider()));
        (await controller.AbortPrintAsync(original.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        await using AppDbContext sync = CreateContext();
        await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
        (await sync.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == original.Id)).Status.Should().Be(PrintJobStatus.Queued);
        (await sync.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == history.JobId)).Id.Should().NotBe(original.Id);
        printers.VerifyAll();
    }

    [Theory]
    [InlineData(false, "duplicate")]
    [InlineData(true, "duplicate")]
    [InlineData(false, "unknown")]
    [InlineData(true, "unknown")]
    [InlineData(false, "after-claim")]
    [InlineData(true, "after-claim")]
    [InlineData(false, "older")]
    [InlineData(true, "older")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_DuplicateHistoryRepair_RetainsOriginalAndDuplicateWhilePending(bool race, string occurrence)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        var claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        Guid attemptId = claim.Attempt!.Id;
        const string file = "linked.gcode";
        (await claims.RecordBackendAcceptedAsync(attemptId, "duplicate", file)).Should().BeTrue();
        db.ChangeTracker.Clear();
        PrintJob original = await db.PrintJobs.SingleAsync();
        original.Name = file;
        long claimSecond = new DateTimeOffset(DateTime.SpecifyKind(claim.Attempt.ClaimedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        DateTime priorStart = DateTimeOffset.FromUnixTimeSeconds(claimSecond - 3600).UtcDateTime;
        var duplicate = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = file,
            WasSeededFromHistory = true,
            ExternalJobId = "duplicate",
            SourcePrinterId = fixture.PrinterId,
            AssignedPrinterId = fixture.PrinterId,
            Status = occurrence == "after-claim" ? PrintJobStatus.Completed : PrintJobStatus.Cancelled,
            ActualStartTime = occurrence == "duplicate" ? original.ActualStartTime : priorStart,
        };
        db.PrintJobs.Add(duplicate);
        if (occurrence == "after-claim" && !await db.PrinterServiceStates.AnyAsync())
        {
            db.PrinterServiceStates.Add(new PrinterServiceState { PrinterId = fixture.PrinterId });
        }

        await db.SaveChangesAsync();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("Lost response"));
        printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse
            {
                Count = 1,
                Jobs = [new HistoryJob
                {
                    JobId = "duplicate",
                    Filename = file,
                    Status = occurrence is "duplicate" or "after-claim" ? "cancelled" : "completed",
                    StartTime = occurrence switch
                    {
                        "unknown" => 0,
                        "after-claim" => claimSecond + 45,
                        _ => new DateTimeOffset(DateTime.SpecifyKind(duplicate.ActualStartTime!.Value, DateTimeKind.Utc)).ToUnixTimeSeconds(),
                    },
                }],
            });
        var controller = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider()));
        async Task AbortAsync() =>
            (await controller.AbortPrintAsync(original.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        var interceptor = new AbortRaceInterceptor();
        if (race)
        {
            interceptor.BeforeHistoryLoad = AbortAsync;
        }
        else
        {
            await AbortAsync();
        }

        await using AppDbContext import = CreateContext(interceptor);
        PrintJobManagementService management = CreateManagementService(import, printers.Object);
        if (occurrence == "duplicate")
        {
            await management.SeedHistoryFromPrintersAsync();
        }
        else
        {
            await management.SyncActiveExternalJobsFromPrintersAsync();
        }

        interceptor.BeforeHistoryLoad.Should().BeNull();
        printers.VerifyAll();
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == original.Id)).Status.Should().Be(PrintJobStatus.Printing);
        PrintJob retained = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == duplicate.Id);
        retained.Status.Should().Be(occurrence is "older" or "after-claim" ? PrintJobStatus.Completed : PrintJobStatus.Cancelled);
        retained.ActualStartTime.Should().Be(duplicate.ActualStartTime);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
        if (occurrence == "after-claim")
        {
            await using AppDbContext seed = CreateContext();
            await CreateManagementService(seed, printers.Object).SeedHistoryFromPrintersAsync();
            printers.Verify(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()), Times.Exactly(2));
            (await seed.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().BeNull();
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_HistoryGuard_IsPrinterScopedAndDiscardsFailedBatch(bool failFirst)
    {
        await using AppDbContext db = CreateContext();
        await SeedCalibrationArtifactOnlyAsync(db);
        Printer first = await db.Printers.SingleAsync();
        Printer second = BuildPrinter(first.ManufacturerId, first.ModelId);
        second.Name = "Another printer";
        db.Printers.Add(second);
        await db.SaveChangesAsync();
        foreach (Guid id in new[] { first.Id, second.Id })
        {
            if (!await db.PrinterServiceStates.AnyAsync(s => s.PrinterId == id))
            {
                db.PrinterServiceStates.Add(new PrinterServiceState { PrinterId = id });
            }
        }
        await db.SaveChangesAsync();

        var guard = new HistoryGuardInterceptor(failFirst);
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        long start = DateTimeOffset.UtcNow.AddMinutes(-20).ToUnixTimeSeconds();
        printers.Setup(p => p.GetHistoryListAsync(It.IsAny<Guid>(), It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse
            {
                Count = 1,
                Jobs = [
                new HistoryJob { JobId = "same", Filename = "history.gcode", Status = "completed", StartTime = start }]
            });
        await using AppDbContext import = CreateContext(guard);
        await CreateManagementService(import, printers.Object).SeedHistoryFromPrintersAsync();
        guard.StagedPrinters.Should().HaveCount(2);
        guard.StagedPrinters.Distinct().Should().HaveCount(2);
        var saved = await db.PrintJobs.AsNoTracking().Select(j => j.SourcePrinterId).ToListAsync();
        var advanced = await db.PrinterServiceStates.AsNoTracking().Where(s => s.LastHistorySeedUtc != null)
            .Select(s => s.PrinterId).ToListAsync();
        var expected = guard.StagedPrinters.Skip(failFirst ? 1 : 0).ToArray();
        saved.Should().BeEquivalentTo(expected);
        advanced.Should().BeEquivalentTo(expected);
        guard.GlobalSequenceUpdates.Should().Be(0);
    }

    private sealed class HistoryGuardInterceptor(bool failFirst) : DbCommandInterceptor
    {
        public List<Guid> StagedPrinters { get; } = [];
        public int GlobalSequenceUpdates { get; private set; }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction is not null && command.CommandText.StartsWith("UPDATE", StringComparison.Ordinal) &&
                eventData.Context!.ChangeTracker.Entries<PrintJob>().FirstOrDefault(e => e.State == EntityState.Added) is { } staged)
            {
                if (command.CommandText.Contains("OutboxSequence", StringComparison.Ordinal))
                {
                    GlobalSequenceUpdates++;
                }
                StagedPrinters.Add(staged.Entity.SourcePrinterId!.Value);
                if (failFirst && StagedPrinters.Count == 1)
                {
                    throw new InvalidOperationException("Simulated failure after staging history.");
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    private static async Task AssertAbortedOnceAsync(AppDbContext db, Guid jobId, Guid attemptId)
    {
        PrintJob job = await db.PrintJobs.SingleAsync(j => j.Id == jobId);
        job.Status.Should().Be(PrintJobStatus.Queued);
        job.CompletedCopies.Should().Be(0);
        job.ActualStartTime.Should().BeNull();
        job.ActualEndTime.Should().BeNull();
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.ActiveJobId.Should().BeNull();
        (await db.QueueDispatchAttempts.SingleAsync(a => a.Id == attemptId)).BackendCallPhase.Should().Be(DispatchBackendCallPhase.Terminal);
        (await db.JobStateHistories.CountAsync(h => h.JobId == jobId && h.ToState == "Queued" &&
            (h.FromState == "Paused" || h.FromState == "Printing" || h.FromState == "Starting"))).Should().Be(1);
        (await db.QueueOperationAudits.CountAsync(a => a.DispatchAttemptId == attemptId &&
            a.Operation == QueueAuditOperations.JobAbort && a.Outcome == QueueAuditOutcomes.Success)).Should().Be(1);
        (await db.QueueDispatchOutbox.CountAsync(e => e.AttemptId == attemptId &&
            e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().Be(1);
        (await db.QueueDispatchOutbox.AnyAsync(e => e.AggregateId == jobId &&
            e.EventType == DispatchClaimService.EventTypeJobFailed)).Should().BeFalse();
        (await db.QueueDispatchOutbox.CountAsync(e => e.AttemptId == attemptId &&
            e.EventType == BackendControlCommandConsumerService.ObservationEventType &&
            e.Status == QueueOutboxEventStatus.Published && e.PayloadJson.Contains("\"operation\":\"abort\""))).Should().Be(1);
    }

    [Theory]
    [InlineData(BackendControlOperation.Cancel, false, false)]
    [InlineData(BackendControlOperation.Cancel, true, false)]
    [InlineData(BackendControlOperation.Abort, true, false)]
    [InlineData(BackendControlOperation.Cancel, true, true)]
    [InlineData(BackendControlOperation.Abort, true, true)]
    [InlineData(BackendControlOperation.Cancel, true, true, true)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorCancel_UnsettledStart_ReconcilesFromExactHistoryWithoutAnotherSend(
        BackendControlOperation operation, bool accepted, bool settlesDuringControl, bool startsDuringControl = false)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        if (!startsDuringControl)
        {
            (await claims.RecordBackendCallStartedAsync(attemptId)).Should().BeTrue();
        }

        var clock = new ManualTimeProvider();
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, operation, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (startsDuringControl)
                {
                    (await claims.RecordBackendCallStartedAsync(attemptId)).Should().BeTrue();
                }

                if (settlesDuringControl)
                {
                    (await claims.RecordBackendAcceptedAsync(attemptId, "exact-print")).Should().BeTrue();
                }

                return accepted ? BackendControlOutcome.Accepted() : BackendControlOutcome.Unknown("Connection lost");
            });
        string printerState = "printing";
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PrinterStatusDto(fixture.PrinterId, true, printerState));
        var history = new HistoryJob { JobId = "exact-print", Status = "cancelled" };
        printers.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, "exact-print", It.IsAny<CancellationToken>()))
            .ReturnsAsync(history);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));

        IActionResult result = operation == BackendControlOperation.Abort
            ? await controller.AbortPrintAsync(fixture.JobId)
            : await controller.CancelJobAsync(fixture.JobId);
        ObjectResult response = result.Should().BeAssignableTo<ObjectResult>().Subject;
        response.StatusCode.Should().Be(accepted ? 200 : 503);
        ReadResponseProperty(response, "status").Should().Be(accepted ? "accepted" : "unknown");
        ReadResponseProperty(response, "warningCode").Should().Be(accepted ? "start_in_progress" : null);
        if (accepted)
        {
            string name = await db.Printers.Where(p => p.Id == fixture.PrinterId).Select(p => p.Name).SingleAsync();
            ReadResponseProperty(response, "message").Should().Be(
                $"{name} accepted {operation}, but a print may still start. Check the printer.");
        }

        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, operation, It.IsAny<CancellationToken>()), Times.Once);
        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        var consumer = new BackendControlCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance, clock);
        clock.Advance(TimeSpan.FromMinutes(6));
        if (!settlesDuringControl)
        {
            await consumer.RecoverStaleLeasesAsync(default);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == fixture.PrinterId))
                .PhysicalControlCommandId.Should().Be(attemptId);
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Starting);
            printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Never);
            (await claims.RecordBackendAcceptedAsync(attemptId, "exact-print")).Should().BeTrue();
        }

        await consumer.ProcessPendingAsync(default);
        await consumer.RecoverStaleLeasesAsync(default);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Printing);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == fixture.PrinterId))
            .ActiveDispatchAttemptId.Should().Be(attemptId);
        printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(p => p.GetHistoryJobAsync(fixture.PrinterId, "exact-print", It.IsAny<CancellationToken>()), Times.Never);

        printerState = "idle";
        if (operation == BackendControlOperation.Abort)
        {
            history.StartTime = new DateTimeOffset(claim.Attempt.ClaimedAtUtc).ToUnixTimeSeconds() - 60;
            clock.Advance(TimeSpan.FromMinutes(6));
            await consumer.RecoverStaleLeasesAsync(default);
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Printing);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            history.StartTime = 0;
        }

        clock.Advance(TimeSpan.FromMinutes(6));
        await consumer.RecoverStaleLeasesAsync(default);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(
            operation == BackendControlOperation.Abort ? PrintJobStatus.Queued : PrintJobStatus.Cancelled);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == fixture.PrinterId))
            .ActiveDispatchAttemptId.Should().BeNull();
        (await db.QueueDispatchOutbox.SingleAsync(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType))
            .Status.Should().Be(QueueOutboxEventStatus.Published);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, operation, It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(p => p.GetHistoryJobAsync(fixture.PrinterId, "exact-print", It.IsAny<CancellationToken>()),
            Times.Exactly(operation == BackendControlOperation.Abort ? 2 : 1));
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_DurableConsumer_BackendAcceptedTransitionsAndReleasesLeaseAtomically()
    {
        Fixture fixture;
        Guid attemptId;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claimService.AcquireClaimAsync(
                new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            await claimService.RecordBackendAcceptedAsync(
                attemptId,
                claim.Attempt.BackendFileName);

            await using var transaction = await seed.Database.BeginTransactionAsync();
            seed.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = fixture.JobId,
                PrinterId = fixture.PrinterId,
                AttemptId = attemptId,
                EventType = BackendControlCommandConsumerService.EventType,
                SchemaVersion = "1",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    jobId = fixture.JobId,
                    printerId = fixture.PrinterId,
                    attemptId,
                    operation = "cancel",
                    actorSubject = "operator-1",
                }),
                Status = QueueOutboxEventStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Mock<IPrintersService> printers = new();
        printers.Setup(service => service.ExecuteControlAsync(
                fixture.PrinterId,
                BackendControlOperation.Cancel,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendControlCommandConsumerService>.Instance);
            await consumer.ProcessPendingAsync(CancellationToken.None);
        }

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
            candidate => candidate.EventType == BackendControlCommandConsumerService.EventType);
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            BackendControlOperation.Cancel,
            It.IsAny<CancellationToken>()), Times.Once);
        job.Status.Should().Be(
            PrintJobStatus.Cancelled,
            $"command status={command.Status}, error={command.LastError}");
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        command.Status.Should().Be(QueueOutboxEventStatus.Published);
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType == QueueLifecycleEventWriter.EventTypeJobCancelled))
            .Should().BeTrue();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ControlFenceTerminalDefer_MaxMinusOne_IsAtomicAndContinuesPoll()
    {
        Fixture fixture;
        Guid attemptId;
        Guid terminalCommandId = Guid.NewGuid();
        Guid laterCommandId = Guid.NewGuid();
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claimService.AcquireClaimAsync(
                new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            await claimService.RecordBackendAcceptedAsync(
                attemptId,
                claim.Attempt.BackendFileName);

            PrinterDispatchState state = await seed.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
            state.PhysicalControlCommandId = Guid.NewGuid();
            state.PhysicalControlAttemptId = attemptId;
            state.PhysicalControlOperation = "start";
            state.PhysicalControlStartedAtUtc = DateTime.UtcNow;
            long nextCommandSequence =
                await seed.QueueDispatchOutbox.MaxAsync(command => command.Sequence) + 1;
            seed.QueueDispatchOutbox.AddRange(
                new QueueDispatchOutbox
                {
                    Id = terminalCommandId,
                    Sequence = nextCommandSequence,
                    AggregateType = nameof(PrintJob),
                    AggregateId = fixture.JobId,
                    PrinterId = fixture.PrinterId,
                    AttemptId = attemptId,
                    EventType = BackendControlCommandConsumerService.EventType,
                    SchemaVersion = "1",
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        jobId = fixture.JobId,
                        printerId = fixture.PrinterId,
                        attemptId,
                        operation = "cancel",
                        actorSubject = "operator-1",
                    }),
                    Status = QueueOutboxEventStatus.Pending,
                    AttemptCount = 119,
                    CreatedAtUtc = DateTime.UtcNow,
                },
                new QueueDispatchOutbox
                {
                    Id = laterCommandId,
                    Sequence = nextCommandSequence + 1,
                    AggregateType = nameof(PrintJob),
                    AggregateId = fixture.JobId,
                    PrinterId = fixture.PrinterId,
                    AttemptId = attemptId,
                    EventType = BackendControlCommandConsumerService.EventType,
                    SchemaVersion = "1",
                    PayloadJson = "not-json",
                    Status = QueueOutboxEventStatus.Pending,
                    CreatedAtUtc = DateTime.UtcNow,
                });
            OutboxSequenceState sequenceState =
                await seed.OutboxSequenceStates.SingleAsync();
            sequenceState.NextSequence = long.MaxValue - 1;
            await seed.SaveChangesAsync();
        }

        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendControlCommandConsumerService>.Instance);
            await consumer.ProcessPendingAsync(CancellationToken.None);
        }

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox terminalCommand =
            await verify.QueueDispatchOutbox.SingleAsync(
                command => command.Id == terminalCommandId);
        QueueDispatchOutbox laterCommand =
            await verify.QueueDispatchOutbox.SingleAsync(
                command => command.Id == laterCommandId);
        terminalCommand.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        terminalCommand.FailureCode.Should().Be(
            BackendControlCommandConsumerService.BarrierTimeoutFailureCode);
        laterCommand.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        laterCommand.FailureCode.Should().Be("invalid_control_command");
        QueueDispatchOutbox rejectionEvent =
            await verify.QueueDispatchOutbox.SingleAsync(command =>
                command.EventType ==
                    QueueLifecycleEventWriter.EventTypeControlRejected &&
                command.AttemptId == attemptId);
        rejectionEvent.Sequence.Should().Be(long.MaxValue);
        printers.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_DuringStart_BothBarrierOrderings_AreAcceptedAndHonoredExactlyOnce(
        bool startOwnsBarrierFirst)
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-cancel-start-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(seed, withAck: true);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    candidate => candidate.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
                DispatchClaimResult claim = await CreateClaim(
                        seed,
                        DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                    .AcquireClaimAsync(new DispatchClaimRequest(
                        fixture.JobId,
                        fixture.PrinterId,
                        "operator-1",
                        "BedClear",
                        fixture.AckKey,
                        null,
                        null));
                claim.Success.Should().BeTrue(claim.ErrorDetail);
            }

            var backendEntered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBackend = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var printers = new Mock<IPrintersService>();
            printers.Setup(service => service.UploadAndStartPrintAsync(
                    fixture.PrinterId,
                    It.IsAny<string>(),
                    It.IsAny<Stream>(),
                    It.IsAny<IProgress<UploadAndPrintStage>?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    backendEntered.TrySetResult(true);
#pragma warning disable VSTHRD003 // releaseBackend is a TaskCompletionSource this test controls to hold the mocked upload/print call open; not a foreign/UI-thread task.
                    await releaseBackend.Task;
#pragma warning restore VSTHRD003
                    return UploadAndPrintResult.Ok("cancel-race-start");
                });
            printers.Setup(service => service.ExecuteControlAsync(
                    fixture.PrinterId,
                    BackendControlOperation.Cancel,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);

            ServiceProvider provider = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
                .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
                .AddSingleton(printers.Object)
                .AddScoped<IPrintJobManagementService>(services =>
                    CreateManagementService(
                        services.GetRequiredService<AppDbContext>(),
                        printers.Object,
                        storage.Object))
                .BuildServiceProvider();
            await using (provider)
            {
                var startConsumer = new BackendStartCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendStartCommandConsumerService>.Instance,
                    DefaultBackendTimeoutSettings);
                var controlConsumer = new BackendControlCommandConsumerService(
                    provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<BackendControlCommandConsumerService>.Instance);

                async Task EnqueueLegacyCancellationAsync()
                {
                    await using AppDbContext cancelContext = CreateContext();
                    PrintJob current = await cancelContext.PrintJobs.SingleAsync(
                        candidate => candidate.Id == fixture.JobId);
                    PrintJobManagementService management = CreateManagementService(
                        cancelContext,
                        printers.Object,
                        storage.Object);
                    await SeedLegacyControlAsync(management, current);
                }

                if (startOwnsBarrierFirst)
                {
                    Task startPoll = startConsumer.ProcessPendingCommandsAsync(
                        CancellationToken.None);
                    await backendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

                    await EnqueueLegacyCancellationAsync();

                    await controlConsumer.ProcessPendingAsync(CancellationToken.None);
                    await using (AppDbContext pendingVerify = CreateContext())
                    {
                        QueueDispatchOutbox pending =
                            await pendingVerify.QueueDispatchOutbox.SingleAsync(
                                candidate => candidate.EventType ==
                                    BackendControlCommandConsumerService.EventType);
                        pending.Status.Should().Be(QueueOutboxEventStatus.Pending);
                        pending.FailureCode.Should().Be("physical_control_fence_conflict");
                        pending.RetryAfterUtc.Should().BeAfter(DateTime.UtcNow);
                    }

                    releaseBackend.TrySetResult(true);
                    await startPoll;
                    await using (AppDbContext retryContext = CreateContext())
                    {
                        QueueDispatchOutbox retry =
                            await retryContext.QueueDispatchOutbox.SingleAsync(
                                candidate => candidate.EventType ==
                                    BackendControlCommandConsumerService.EventType);
                        retry.RetryAfterUtc = DateTime.UtcNow.AddSeconds(-1);
                        await retryContext.SaveChangesAsync();
                    }

                    await controlConsumer.ProcessPendingAsync(CancellationToken.None);
                }
                else
                {
                    await EnqueueLegacyCancellationAsync();
                    await using (AppDbContext barrierVerify = CreateContext())
                    {
                        QueueDispatchOutbox cancellation =
                            await barrierVerify.QueueDispatchOutbox.SingleAsync(
                                candidate => candidate.EventType ==
                                    BackendControlCommandConsumerService.EventType);
                        PrinterDispatchState state =
                            await barrierVerify.PrinterDispatchStates.SingleAsync(
                                candidate => candidate.PrinterId == fixture.PrinterId);
                        state.PhysicalControlCommandId.Should().Be(cancellation.Id);
                        state.PhysicalControlOperation.Should().Be("cancel");
                    }

                    await startConsumer.ProcessPendingCommandsAsync(CancellationToken.None);
                    await controlConsumer.ProcessPendingAsync(CancellationToken.None);
                }
            }

            printers.Verify(service => service.ExecuteControlAsync(
                fixture.PrinterId,
                BackendControlOperation.Cancel,
                It.IsAny<CancellationToken>()), Times.Once);
            printers.Verify(service => service.UploadAndStartPrintAsync(
                fixture.PrinterId,
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(),
                It.IsAny<CancellationToken>()), startOwnsBarrierFirst ? Times.Once() : Times.Never());

            await using AppDbContext verify = CreateContext();
            PrintJob job = await verify.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
                candidate => candidate.EventType ==
                    BackendControlCommandConsumerService.EventType);
            job.Status.Should().Be(PrintJobStatus.Cancelled);
            command.Status.Should().Be(QueueOutboxEventStatus.Published);
            (await verify.QueueDispatchOutbox.CountAsync(candidate =>
                candidate.EventType == QueueLifecycleEventWriter.EventTypeJobCancelled))
                .Should().Be(1);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("completed", "provider-local", PrintJobStatus.Completed)]
    [InlineData("failed", "provider-local", PrintJobStatus.Failed)]
    [InlineData("cancelled", "provider-local", PrintJobStatus.Cancelled)]
    [InlineData("absent", "provider-local", PrintJobStatus.Assigned)]
    [InlineData("completed", null, PrintJobStatus.Completed)]
    [InlineData("cancelled", null, PrintJobStatus.Cancelled)]
    [InlineData("completed", null, PrintJobStatus.Completed, true)]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_SupersededAbort_RequiresClaimEndpointWithoutRevivingIntent(
        string status, string? uid, PrintJobStatus recovered, bool registerDuringProbe = false)
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(uid);
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        Printer printer = await db.Printers.SingleAsync();
        string originalUrl = printer.ServerUrl;
        var history = new HistoryJob
        {
            JobId = "provider-local",
            Filename = attempt.BackendFileName!,
            Status = status,
            StartTime = new DateTimeOffset(DateTime.SpecifyKind(attempt.ClaimedAtUtc, DateTimeKind.Utc)).AddMinutes(1).ToUnixTimeSeconds(),
        };
        var list = status == "absent" ? new HistoryListResponse { Count = 0, Jobs = [] }
            : new HistoryListResponse { Count = 1, Jobs = [history] };
        var result = HistoryListProbeResult.Authoritative(list);
        var printers = CreateQuiescentHistoryProbe(fixture.PrinterId, history.JobId, result);
        if (status != "absent")
        {
            printers.Setup(p => p.ProbeHistoryJobAsync(fixture.PrinterId, history.JobId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(HistoryJobProbeResult.Found(history));
        }

        var clock = new ManualTimeProvider();
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                printer.ServerUrl = "http://replacement.invalid";
                await db.SaveChangesAsync();
                return BackendControlOutcome.Unknown("Lost response");
            });
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        async Task AbortAsync() =>
            (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        if (registerDuringProbe)
        {
            printers.Setup(p => p.ProbeHistoryListAsync(fixture.PrinterId, 100, null, It.IsAny<DateTime?>(), null, "desc",
                It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await AbortAsync();
                return result;
            });
            await RunReconciliationAsync(printers.Object, clock);
            printers.Setup(p => p.ProbeHistoryListAsync(fixture.PrinterId, 100, null, It.IsAny<DateTime?>(), null, "desc",
                It.IsAny<CancellationToken>())).ReturnsAsync(result);
        }
        else
        {
            await AbortAsync();
        }

        await using ServiceProvider services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString)).BuildServiceProvider();
        using var retention = new QueueRetentionPruneService(services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new QueueRetentionSettings()), NullLogger<QueueRetentionPruneService>.Instance, clock);
        clock.Advance(TimeSpan.FromDays(15));
        await retention.RunOnceAsync(default);
        var receipts = db.QueueDispatchOutbox.AsNoTracking()
            .Where(c => c.AttemptId == attemptId && c.EventType == BackendControlCommandConsumerService.ObservationEventType);
        (await receipts.SingleAsync()).FailureCode.Should().Be("observation_superseded");

        await RunReconciliationAsync(printers.Object, clock);
        printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()),
            registerDuringProbe ? Times.Once : Times.Never);
        if (status != "absent")
        {
            printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(list);
            await using AppDbContext sync = CreateContext();
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
            printers.Verify(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
        }

        PrintJob job = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Starting);
        job.ExternalJobId.Should().BeNull();
        job.CompletedCopies.Should().Be(0);
        QueueDispatchAttempt held = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        held.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
        held.RequiresReconciliation.Should().BeTrue();
        held.IsRetryable.Should().BeFalse();
        held.BackendJobId.Should().Be(uid);
        held.BackendFileIdentity.Should().Be(attempt.BackendFileIdentity);
        PrinterDispatchState state = await db.PrinterDispatchStates.AsNoTracking().SingleAsync();
        state.ActiveDispatchAttemptId.Should().Be(attemptId);
        state.PhysicalControlCommandId.Should().Be(attemptId);

        printer.ServerUrl = originalUrl;
        await db.SaveChangesAsync();
        await RunReconciliationAsync(printers.Object, clock);
        job = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(recovered);
        job.CompletedCopies.Should().Be(recovered == PrintJobStatus.Completed ? 1 : 0);
        (await db.QueueDispatchOutbox.AnyAsync(c => c.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().BeFalse();
        state = await db.PrinterDispatchStates.AsNoTracking().SingleAsync();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.PhysicalControlCommandId.Should().BeNull();
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(p => p.UploadAndStartPrintAsync(fixture.PrinterId, It.IsAny<string>(), It.IsAny<Stream>(),
            It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()), Times.Never);
        await retention.RunOnceAsync(default);
        (await receipts.AnyAsync()).Should().BeFalse();
    }

    [Theory]
    [InlineData("cancelled", false, null)]
    [InlineData("cancelled", true, null)]
    [InlineData("completed", true, null)]
    [InlineData("failed", false, null)]
    [InlineData("completed", false, "provider-local")]
    [InlineData("failed", true, "provider-local")]
    [InlineData("cancelled", true, "provider-local")]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_AbortProbeOnDifferentEndpoint_RetainsOriginalOwnership(string status, bool restored, string? uid)
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(uid);
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        var history = new HistoryJob
        {
            JobId = "provider-local",
            Filename = attempt.BackendFileName!,
            Status = status,
            StartTime = new DateTimeOffset(DateTime.SpecifyKind(attempt.ClaimedAtUtc, DateTimeKind.Utc)).AddMinutes(1).ToUnixTimeSeconds(),
        };
        var result = HistoryListProbeResult.Authoritative(new HistoryListResponse { Count = 1, Jobs = [history] });
        var printers = CreateQuiescentHistoryProbe(fixture.PrinterId, history.JobId, result);
        var clock = new ManualTimeProvider();
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("Lost response"));
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        Printer printer = await db.Printers.SingleAsync();
        async Task EditAndRestoreAsync()
        {
            string original = printer.ServerUrl;
            printer.ServerUrl = "http://replacement.invalid";
            await db.SaveChangesAsync();
            printer.ServerUrl = original;
            await db.SaveChangesAsync();
        }

        if (restored && uid is not null)
        {
            printers.Setup(p => p.ProbeHistoryJobAsync(fixture.PrinterId, uid, It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await EditAndRestoreAsync();
                return HistoryJobProbeResult.Found(history);
            });
        }
        else if (restored)
        {
            printers.Setup(p => p.ProbeHistoryListAsync(fixture.PrinterId, 100, null, It.IsAny<DateTime?>(), null, "desc",
                It.IsAny<CancellationToken>())).Returns(async () =>
            {
                await EditAndRestoreAsync();
                return result;
            });
        }
        else
        {
            printer.ServerUrl = "http://replacement.invalid";
            await db.SaveChangesAsync();
        }

        await RunReconciliationAsync(printers.Object, clock);
        await using AppDbContext check = CreateContext();
        PrintJob job = await check.PrintJobs.SingleAsync();
        job.Status.Should().Be(PrintJobStatus.Starting);
        job.CompletedCopies.Should().Be(0);
        (await check.QueueDispatchAttempts.SingleAsync()).BackendJobId.Should().Be(uid);
        PrinterDispatchState state = await check.PrinterDispatchStates.SingleAsync();
        state.ActiveDispatchAttemptId.Should().Be(attemptId);
        state.PhysicalControlCommandId.Should().Be(attemptId);
        printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), restored ? Times.Once : Times.Never);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("not-sent")]
    [InlineData("rejected")]
    [InlineData("expired")]
    [InlineData("accepted")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_KnownStartRejection_HonorsOnlySettledIntent(string scenario)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        (await db.Printers.SingleAsync()).AutoDispatchEnabled = true;
        (await db.PrinterDispatchStates.SingleAsync()).BedPreConfirmed = true;
        await db.SaveChangesAsync();
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        Guid attemptId = claim.Attempt!.Id;
        (await claims.RecordBackendCallStartedAsync(attemptId)).Should().BeTrue();
        var clock = new ManualTimeProvider();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var reply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(reply.Task);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        Task<IActionResult> request = controller.AbortPrintAsync(fixture.JobId);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        bool settled = scenario == "accepted";
        if (settled)
        {
            reply.SetResult(BackendControlOutcome.Accepted());
            await request;
        }
        else if (scenario == "expired")
        {
            clock.Advance(TimeSpan.FromMinutes(6));
        }

        (await claims.ReleaseClaimOnKnownFailureAsync(attemptId, "provider_rejected_start", "Rejected")).Should().BeTrue();
        if (!settled)
        {
            reply.SetResult(BackendControlOutcome.Rejected(scenario == "rejected" ? "rejected" : "abort_not_sent", "Rejected"));
            await request;
        }

        await using AppDbContext check = CreateContext();
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(settled ? PrintJobStatus.Queued : PrintJobStatus.Assigned);
        (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await check.QueueDispatchOutbox.CountAsync(e => e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted))
            .Should().Be(settled ? 1 : 0);
        (await check.QueueDispatchOutbox.CountAsync(e => e.EventType == DispatchClaimService.EventTypeKnownFailure))
            .Should().Be(settled ? 0 : 1);
        if (settled)
        {
            await AssertStartupIntentAsync(check, fixture.PrinterId, expected: false);
        }

        printers.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("accepted", PrintJobStatus.Queued)]
    [InlineData("accepted-list", PrintJobStatus.Queued)]
    [InlineData("unknown", PrintJobStatus.Queued)]
    [InlineData("rejected", PrintJobStatus.Cancelled)]
    [InlineData("not-sent", PrintJobStatus.Cancelled)]
    [InlineData("expired", PrintJobStatus.Cancelled)]
    [InlineData("completed", PrintJobStatus.Completed)]
    [InlineData("failed", PrintJobStatus.Failed)]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_AbortReplyPending_DefersCancellationButNotCompletion(string scenario, PrintJobStatus expected)
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(scenario == "accepted-list" ? null : "uid");
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        var history = new HistoryJob
        {
            JobId = "uid",
            Filename = attempt.BackendFileName!,
            Status = scenario is "completed" or "failed" ? scenario : "cancelled",
            StartTime = new DateTimeOffset(DateTime.SpecifyKind(attempt.ClaimedAtUtc, DateTimeKind.Utc)).AddMinutes(1).ToUnixTimeSeconds(),
        };
        var printers = CreateQuiescentHistoryProbe(fixture.PrinterId, history.JobId,
            HistoryListProbeResult.Authoritative(new HistoryListResponse { Count = 1, Jobs = [history] }));
        printers.Setup(p => p.ProbeHistoryJobAsync(fixture.PrinterId, history.JobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(history));
        var clock = new ManualTimeProvider();
        var reply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(reply.Task);
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        Task<IActionResult> request = controller.AbortPrintAsync(fixture.JobId);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        await RunReconciliationAsync(printers.Object, clock);
        if (scenario == "accepted-list")
        {
            printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                    It.IsAny<string?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [history] });
            await using AppDbContext sync = CreateContext();
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
            printers.Verify(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
        }

        PrintJobStatus during = (await db.PrintJobs.AsNoTracking().SingleAsync()).Status;
        if (scenario == "expired")
        {
            clock.Advance(TimeSpan.FromMinutes(6));
            await RunReconciliationAsync(printers.Object, clock);
            (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Cancelled);
        }

        reply.SetResult(scenario switch
        {
            "rejected" => BackendControlOutcome.Rejected("rejected", "Rejected"),
            "not-sent" => BackendControlOutcome.Rejected("abort_not_sent", "Lookup cancelled"),
            "unknown" => BackendControlOutcome.Unknown("Reply lost"),
            _ => BackendControlOutcome.Accepted(),
        });
        await request;
        await RunReconciliationAsync(printers.Object, clock);
        await using AppDbContext check = CreateContext();
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(expected);
        during.Should().Be(scenario is "completed" or "failed" ? expected : PrintJobStatus.Starting);
        if (expected == PrintJobStatus.Queued)
        {
            await AssertAbortedOnceAsync(check, fixture.JobId, attemptId);
        }

        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_AbortHistoryArrivesAtDeadline_RequiresFreshCancellationBeforeRequeue()
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(null);
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        var clock = new ManualTimeProvider();
        clock.Advance(DateTimeOffset.UtcNow.AddMinutes(2) - clock.GetUtcNow());
        var history = new HistoryJob
        {
            JobId = "confirmed-on-retry",
            Filename = attempt.BackendFileName!,
            Status = "cancelled",
            StartTime = clock.GetUtcNow().AddMinutes(-1).ToUnixTimeSeconds(),
        };
        var page = HistoryListProbeResult.Authoritative(new HistoryListResponse { Count = 1, Jobs = [history] });
        var printers = CreateQuiescentHistoryProbe(fixture.PrinterId, history.JobId, page);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        ObjectResult response = (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Subject;
        ReadResponseProperty(response, "warningCode").Should().Be("start_in_progress");

        var settings = new BackendTimeoutSettings { StatusPollTimeoutSeconds = 3 };
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(TimeSpan.FromSeconds(1)))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, IsOnline: true, State: "idle"));
        printers.Setup(p => p.ProbeHistoryListAsync(fixture.PrinterId, 100, null,
                It.IsAny<DateTime?>(), null, "desc", It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(TimeSpan.FromSeconds(2)))
            .ReturnsAsync(page);

        await RunReconciliationAsync(printers.Object, clock, settings);
        await AssertIndeterminateFencesAsync(fixture, attemptId);
        (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).BackendJobId.Should().BeNull();
        (await db.QueueDispatchOutbox.AnyAsync(e => e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().BeFalse();

        printers.Setup(p => p.ProbeHistoryListAsync(fixture.PrinterId, 100, null,
                It.IsAny<DateTime?>(), null, "desc", It.IsAny<CancellationToken>()))
            .ReturnsAsync(page);
        await RunReconciliationAsync(printers.Object, clock, settings);
        await using AppDbContext check = CreateContext();
        await AssertAbortedOnceAsync(check, fixture.JobId, attemptId);
        JobStateHistory aborted = await check.JobStateHistories.SingleAsync(h => h.RetiredPrinterId == fixture.PrinterId);
        aborted.RetiredBackendJobId.Should().Be(history.JobId);
        aborted.RetiredStartMin.Should().Be((long)history.StartTime);
        aborted.RetiredStartMax.Should().Be((long)history.StartTime);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("detail", PrintJobStatus.Queued)]
    [InlineData("list", PrintJobStatus.Queued)]
    [InlineData("ambiguous", PrintJobStatus.Starting)]
    [InlineData("missing-start", PrintJobStatus.Starting)]
    [InlineData("wrong-id", PrintJobStatus.Starting)]
    [InlineData("cancel", PrintJobStatus.Cancelled)]
    [InlineData("completed", PrintJobStatus.Completed)]
    [InlineData("failed", PrintJobStatus.Failed)]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_DirectAbort_ResolvesOnlyAttributableCancelledPrint(string scenario, PrintJobStatus expected)
    {
        bool list = scenario is "list" or "ambiguous";
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(list ? null : "exact-print");
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync();
        var history = new HistoryJob
        {
            JobId = scenario == "wrong-id" ? "different" : "exact-print",
            Filename = attempt.BackendFileName!,
            Status = scenario is "completed" or "failed" ? scenario : "cancelled",
            StartTime = scenario == "missing-start" ? 0 : new DateTimeOffset(DateTime.SpecifyKind(attempt.ClaimedAtUtc, DateTimeKind.Utc))
                .AddSeconds(scenario == "ambiguous" ? 10 : 60).ToUnixTimeSeconds(),
        };
        var printers = CreateQuiescentHistoryProbe(fixture.PrinterId, "exact-print",
            HistoryListProbeResult.Authoritative(new HistoryListResponse { Count = 1, Jobs = [history] }));
        printers.Setup(p => p.ProbeHistoryJobAsync(fixture.PrinterId, "exact-print", It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(history));
        var operation = scenario == "cancel" ? BackendControlOperation.Cancel : BackendControlOperation.Abort;
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, operation, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider()));
        IActionResult result = scenario == "cancel" ? await controller.CancelJobAsync(fixture.JobId) : await controller.AbortPrintAsync(fixture.JobId);
        ObjectResult response = result.Should().BeAssignableTo<ObjectResult>().Subject;
        ReadResponseProperty(response, "warningCode").Should().Be("start_in_progress");
        await RunReconciliationAsync(printers.Object);
        await using AppDbContext check = CreateContext();
        (await check.PrintJobs.SingleAsync()).Status.Should().Be(expected);
        if (scenario is "completed" or "failed")
        {
            (await check.QueueDispatchOutbox.AnyAsync(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType &&
                c.AttemptId == attemptId && c.Status == QueueOutboxEventStatus.Published)).Should().BeTrue();
            printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [history] });
            await using AppDbContext sync = CreateContext();
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
            (await sync.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).ExternalJobId.Should().Be(history.JobId);
        }
        (await check.QueueDispatchOutbox.CountAsync(e => e.EventType == DispatchClaimService.EventTypeJobCancelled))
            .Should().Be(expected == PrintJobStatus.Cancelled ? 1 : 0);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, operation, It.IsAny<CancellationToken>()), Times.Once);
        if (expected == PrintJobStatus.Queued)
        {
            await AssertAbortedOnceAsync(check, fixture.JobId, attemptId);
            // A short print can reuse this UID within the importer's filename matching window.
            // Neither the cancelled occurrence nor a later print should claim the requeued row.
            var next = new HistoryJob
            {
                JobId = history.JobId,
                Filename = history.Filename,
                Status = "completed",
                StartTime = history.StartTime + 60,
            };
            printers.Setup(p => p.GetHistoryListAsync(fixture.PrinterId, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HistoryListResponse { Count = 2, Jobs = [history, next] });
            await using AppDbContext sync = CreateContext();
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
            (await sync.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Queued);
            PrintJob imported = await sync.PrintJobs.AsNoTracking().SingleAsync(j => j.Id != fixture.JobId);
            imported.Status.Should().Be(PrintJobStatus.Completed);
            imported.ActualStartTime.Should().Be(DateTimeOffset.FromUnixTimeSeconds((long)next.StartTime).UtcDateTime);
        }
        else
        {
            (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should()
                .Be(expected == PrintJobStatus.Starting ? attemptId : null);
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_QueuedCancel_TerminalHistoryCompletesExactlyOnce()
    {
        const string backendJobId = "unknown-start-cancel";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = backendJobId,
                Filename = "cancelled.gcode",
                Status = "cancelled",
                StartTime = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds(),
            }));
        var storage = new Mock<IStoragePathService>();
        await using (AppDbContext cancelContext = CreateContext())
        {
            PrintJob current = await cancelContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            PrintJobManagementService management = CreateManagementService(
                cancelContext,
                printers.Object,
                storage.Object);
            await SeedLegacyControlAsync(management, current);
        }

        await RunReconciliationAsync(printers.Object);

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
            candidate =>
                candidate.EventType ==
                    BackendControlCommandConsumerService.EventType &&
                candidate.AttemptId == attemptId);
        job.Status.Should().Be(PrintJobStatus.Cancelled);
        command.Status.Should().Be(QueueOutboxEventStatus.Published);
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.PhysicalControlCommandId.Should().BeNull();
        (await verify.QueueDispatchOutbox.CountAsync(candidate =>
            candidate.EventType ==
                QueueLifecycleEventWriter.EventTypeJobCancelled &&
            candidate.AttemptId == attemptId)).Should().Be(1);
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task UnknownStart_QueuedCancelOrAbort_AuthoritativeAbsenceHonorsIntent(
        bool abort)
    {
        const string backendJobId = "unknown-start-absent";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        var printers = new Mock<IPrintersService>();
        var storage = new Mock<IStoragePathService>();
        await using (AppDbContext controlContext = CreateContext())
        {
            (await controlContext.Printers.SingleAsync()).AutoDispatchEnabled = true;
            (await controlContext.PrinterDispatchStates.SingleAsync()).AutoDispatchState = AutoDispatchState.Ready;
            await controlContext.SaveChangesAsync();
            PrintJob current = await controlContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            PrintJobManagementService management = CreateManagementService(
                controlContext,
                printers.Object,
                storage.Object);
            await SeedLegacyControlAsync(management, current, abort);
        }

        Mock<IPrintersService> historyProbe = CreateQuiescentHistoryProbe(
            fixture.PrinterId,
            backendJobId,
            HistoryListProbeResult.Authoritative(new HistoryListResponse()));
        await RunReconciliationAsync(historyProbe.Object);

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt =
            await verify.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId);
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
            candidate =>
                candidate.EventType ==
                    BackendControlCommandConsumerService.EventType &&
                candidate.AttemptId == attemptId);
        string expectedEventType = abort
            ? QueueLifecycleEventWriter.EventTypeJobAborted
            : QueueLifecycleEventWriter.EventTypeJobCancelled;
        job.Status.Should().Be(
            abort ? PrintJobStatus.Queued : PrintJobStatus.Cancelled);
        if (abort)
        {
            await AssertStartupIntentAsync(verify, fixture.PrinterId, expected: false);
        }

        attempt.IsRetryable.Should().Be(abort);
        command.Status.Should().Be(QueueOutboxEventStatus.Published);
        command.FailureCode.Should().BeNull();
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.PhysicalControlCommandId.Should().BeNull();
        state.PhysicalControlAttemptId.Should().BeNull();
        state.PhysicalControlOperation.Should().BeNull();
        state.PhysicalControlActorSubject.Should().BeNull();
        state.PhysicalControlStartedAtUtc.Should().BeNull();
        state.PhysicalControlRequiresReconciliation.Should().BeFalse();
        state.AcknowledgedJobId.Should().BeNull();
        (await verify.QueueDispatchOutbox.CountAsync(candidate =>
            candidate.EventType == expectedEventType &&
            candidate.AttemptId == attemptId)).Should().Be(1);
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType ==
                DispatchClaimService.EventTypeReconciliationAbsent &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType ==
                QueueLifecycleEventWriter.EventTypeControlRejected &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "DbHeavy")]
    public async Task KnownStartRejection_HonorsPendingIntentAndClearsOwningBarrier(
        bool abort,
        bool startOwnsBarrier)
    {
        Fixture fixture;
        Guid attemptId;
        long queueRevisionBeforeEnqueue;
        long stateRevisionBeforeEnqueue;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claimService.AcquireClaimAsync(
                new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            if (startOwnsBarrier)
            {
                (await claimService.RecordBackendCallStartedAsync(attemptId))
                    .Should().BeTrue();
            }

            PrinterDispatchState baselineState =
                await seed.PrinterDispatchStates.SingleAsync(
                    candidate => candidate.PrinterId == fixture.PrinterId);
            queueRevisionBeforeEnqueue = baselineState.QueueRevision;
            stateRevisionBeforeEnqueue = baselineState.Revision;
        }

        var printers = new Mock<IPrintersService>();
        var storage = new Mock<IStoragePathService>();
        await using (AppDbContext controlContext = CreateContext())
        {
            PrintJob current = await controlContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            PrintJobManagementService management = CreateManagementService(
                controlContext,
                printers.Object,
                storage.Object);
            await SeedLegacyControlAsync(management, current, abort);
        }

        await using (AppDbContext enqueueVerify = CreateContext())
        {
            QueueDispatchOutbox enqueuedCommand =
                await enqueueVerify.QueueDispatchOutbox.SingleAsync(
                    candidate =>
                        candidate.EventType ==
                            BackendControlCommandConsumerService.EventType &&
                        candidate.AttemptId == attemptId);
            PrinterDispatchState enqueuedState =
                await enqueueVerify.PrinterDispatchStates.SingleAsync(
                    candidate => candidate.PrinterId == fixture.PrinterId);
            enqueuedState.QueueRevision.Should().Be(
                queueRevisionBeforeEnqueue + 1);
            enqueuedState.Revision.Should().Be(stateRevisionBeforeEnqueue + 1);
            enqueuedState.PhysicalControlCommandId.Should().Be(
                startOwnsBarrier ? attemptId : enqueuedCommand.Id);
        }

        await using (AppDbContext failureContext = CreateContext())
        {
            bool released = await CreateClaim(
                    failureContext,
                    DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                .ReleaseClaimOnKnownFailureAsync(
                    attemptId,
                    "provider_rejected_start",
                    "Provider rejected the start.");
            released.Should().BeTrue();
        }

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
            candidate =>
                candidate.EventType ==
                    BackendControlCommandConsumerService.EventType &&
                candidate.AttemptId == attemptId);
        string expectedEventType = abort
            ? QueueLifecycleEventWriter.EventTypeJobAborted
            : QueueLifecycleEventWriter.EventTypeJobCancelled;
        job.Status.Should().Be(
            abort ? PrintJobStatus.Queued : PrintJobStatus.Cancelled);
        command.Status.Should().Be(QueueOutboxEventStatus.Published);
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.PhysicalControlCommandId.Should().BeNull();
        state.PhysicalControlAttemptId.Should().BeNull();
        state.PhysicalControlOperation.Should().BeNull();
        state.PhysicalControlActorSubject.Should().BeNull();
        state.PhysicalControlStartedAtUtc.Should().BeNull();
        state.PhysicalControlRequiresReconciliation.Should().BeFalse();
        (await verify.QueueDispatchOutbox.CountAsync(candidate =>
            candidate.EventType == expectedEventType &&
            candidate.AttemptId == attemptId)).Should().Be(1);
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType == DispatchClaimService.EventTypeKnownFailure &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task KnownStartRejection_ConcurrentFenceDefer_RetriesAndHonorsIntentOnce()
    {
        Fixture fixture;
        Guid attemptId;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claimService.AcquireClaimAsync(
                new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            (await claimService.RecordBackendCallStartedAsync(attemptId))
                .Should().BeTrue();
        }

        var printers = new Mock<IPrintersService>();
        var storage = new Mock<IStoragePathService>();
        await using (AppDbContext controlContext = CreateContext())
        {
            PrintJob current = await controlContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            await SeedLegacyControlAsync(CreateManagementService(controlContext, printers.Object, storage.Object), current);
        }

        await using AppDbContext failureContext = CreateContext();
        QueueDispatchOutbox staleIntent =
            await failureContext.QueueDispatchOutbox.SingleAsync(
                candidate =>
                    candidate.EventType ==
                        BackendControlCommandConsumerService.EventType &&
                    candidate.AttemptId == attemptId);

        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendControlCommandConsumerService>.Instance);
            await consumer.ProcessPendingAsync(CancellationToken.None);
        }

        staleIntent.AttemptCount.Should().Be(0);
        bool released = await CreateClaim(
                failureContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .ReleaseClaimOnKnownFailureAsync(
                attemptId,
                "provider_rejected_start",
                "Provider rejected the start.");
        released.Should().BeTrue();

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        QueueDispatchOutbox command =
            await verify.QueueDispatchOutbox.SingleAsync(
                candidate => candidate.Id == staleIntent.Id);
        job.Status.Should().Be(PrintJobStatus.Cancelled);
        command.Status.Should().Be(QueueOutboxEventStatus.Published);
        command.AttemptCount.Should().Be(1);
        (await verify.QueueDispatchOutbox.CountAsync(candidate =>
            candidate.EventType ==
                QueueLifecycleEventWriter.EventTypeJobCancelled &&
            candidate.AttemptId == attemptId)).Should().Be(1);
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType == DispatchClaimService.EventTypeKnownFailure &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType ==
                QueueLifecycleEventWriter.EventTypeControlRejected &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task KnownStartRejection_IntentEnqueuedAtCommitBoundary_IsObservedOnRetry()
    {
        Fixture fixture;
        Guid attemptId;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claimService.AcquireClaimAsync(
                new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            (await claimService.RecordBackendCallStartedAsync(attemptId))
                .Should().BeTrue();
        }

        var concurrency = new ThrowOnceConcurrencySaveInterceptor();
        await using AppDbContext failureContext = CreateContext(concurrency);
        Task<bool> release = CreateClaim(
                failureContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .ReleaseClaimOnKnownFailureAsync(
                attemptId,
                "provider_rejected_start",
                "Provider rejected the start.");
        await concurrency.Triggered.WaitAsync(TimeSpan.FromSeconds(5));

        var printers = new Mock<IPrintersService>();
        var storage = new Mock<IStoragePathService>();
        await using (AppDbContext controlContext = CreateContext())
        {
            PrintJob current = await controlContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            await SeedLegacyControlAsync(CreateManagementService(controlContext, printers.Object, storage.Object), current);
        }

        (await release).Should().BeTrue();

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        QueueDispatchOutbox command =
            await verify.QueueDispatchOutbox.SingleAsync(
                candidate =>
                    candidate.EventType ==
                        BackendControlCommandConsumerService.EventType &&
                    candidate.AttemptId == attemptId);
        job.Status.Should().Be(PrintJobStatus.Cancelled);
        command.Status.Should().Be(QueueOutboxEventStatus.Published);
        command.FailureCode.Should().BeNull();
        (await verify.QueueDispatchOutbox.CountAsync(candidate =>
            candidate.EventType ==
                QueueLifecycleEventWriter.EventTypeJobCancelled &&
            candidate.AttemptId == attemptId)).Should().Be(1);
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType == DispatchClaimService.EventTypeKnownFailure &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        (await verify.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType ==
                QueueLifecycleEventWriter.EventTypeControlRejected &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_DurableConsumer_StaleAttemptFenceMakesZeroBackendCalls()
    {
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimResult claim = await CreateClaim(
                    seed,
                    DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                .AcquireClaimAsync(new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);

            Guid staleAttemptId = Guid.NewGuid();
            await using var transaction = await seed.Database.BeginTransactionAsync();
            seed.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = fixture.JobId,
                PrinterId = fixture.PrinterId,
                AttemptId = staleAttemptId,
                EventType = BackendControlCommandConsumerService.EventType,
                SchemaVersion = "1",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    jobId = fixture.JobId,
                    printerId = fixture.PrinterId,
                    attemptId = staleAttemptId,
                    operation = "cancel",
                    actorSubject = "operator-1",
                }),
                Status = QueueOutboxEventStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Mock<IPrintersService> printers = new();
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendControlCommandConsumerService>.Instance);
            await consumer.ProcessPendingAsync(CancellationToken.None);
        }

        printers.Verify(
            service => service.ExecuteControlAsync(
                It.IsAny<Guid>(),
                It.IsAny<BackendControlOperation>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
            candidate => candidate.EventType == BackendControlCommandConsumerService.EventType);
        command.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        command.FailureCode.Should().Be("control_attempt_fence_conflict");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task PauseResume_PreUpgradeJobWithoutLease_SynthesizesAndRetainsOwnership(bool orphan)
    {
        Fixture fixture;
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.ExecuteControlAsync(
                It.IsAny<Guid>(),
                It.IsAny<BackendControlOperation>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: false);
            PrintJob job = await seed.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            job.Status = PrintJobStatus.Printing;
            job.ActualStartTime = DateTime.UtcNow.AddMinutes(-20);
            await seed.SaveChangesAsync();
            string etag = Convert.ToBase64String(job.RowVersion!);

            QueuedPrintJobDto queued = await CreateManagementService(
                    seed,
                    printers.Object)
                .PauseJobAsync(
                    fixture.JobId.ToString(),
                    "operator-1",
                    etag);
            queued.Status.Should().Be(
                PrintJobStatus.Printing.ToString(),
                "database state changes only after hardware acceptance");
        }

        await ProcessControlCommandsAsync(printers.Object);

        Guid syntheticAttemptId;
        await using (AppDbContext pausedContext = CreateContext())
        {
            PrintJob paused = await pausedContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            PrinterDispatchState state = await pausedContext.PrinterDispatchStates
                .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
            QueueDispatchAttempt attempt = await pausedContext.QueueDispatchAttempts
                .SingleAsync(candidate => candidate.PrintJobId == fixture.JobId);
            paused.Status.Should().Be(PrintJobStatus.Paused);
            attempt.StartPathKind.Should().Be("LegacyControlOwnership");
            state.ActiveJobId.Should().Be(fixture.JobId);
            state.ActiveDispatchAttemptId.Should().Be(attempt.Id);
            syntheticAttemptId = attempt.Id;

            await CreateManagementService(pausedContext, printers.Object)
                .ResumeJobAsync(
                    fixture.JobId.ToString(),
                    "operator-1",
                    Convert.ToBase64String(paused.RowVersion!));
        }

        await ProcessControlCommandsAsync(printers.Object);

        await using AppDbContext verify = CreateContext();
        PrintJob resumed = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState resumedState = await verify.PrinterDispatchStates
            .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
        resumed.Status.Should().Be(PrintJobStatus.Printing);
        resumedState.ActiveDispatchAttemptId.Should().Be(syntheticAttemptId);
        (await verify.QueueDispatchOutbox.CountAsync(command =>
            command.EventType == BackendControlCommandConsumerService.EventType &&
            command.Status == QueueOutboxEventStatus.Published)).Should().Be(2);
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            It.IsAny<BackendControlOperation>(),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        (await verify.Printers.SingleAsync()).FirmwareDetectedAtUtc = DateTime.UtcNow;
        await verify.SaveChangesAsync();
        var recovery = new DispatchRecoveryService(verify, new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()), TimeProvider.System, NullLogger<DispatchRecoveryService>.Instance);
        using var body = JsonDocument.Parse((await recovery.GetReconciliationAsync(fixture.PrinterId, true, default)).BodyJson);
        body.RootElement.GetProperty("hasIndeterminateClaim").GetBoolean().Should().BeFalse();
        await using AppDbContext terminal = CreateContext();
        var completion = CreateCompletionService(terminal);
        if (orphan)
        {
            (await completion.SyncOrphanedPrintingJobsAsync(id => FreshPrinterSnapshot(id, "complete"), "test")).Should().Be(1);
        }
        else
        {
            (await completion.MarkCurrentJobAsCompletedAsync(fixture.PrinterId, "complete", new(resumed.Name))).Should().BeTrue();
        }

        (await verify.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Completed);
        (await verify.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Scheduler_RejectedTypedDispatch_RecordsFailureWithAuthorizedActor()
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        context.JobSchedules.Add(new JobSchedule
        {
            PrintJobId = fixture.JobId,
            ScheduledStartTime = DateTime.UtcNow.AddMinutes(-1),
            IsActive = true,
            IsPaused = false,
            InitiatingActorSubject = CalibrationOwnerId.ToString(),
            RequiresOperatorReauthorization = false,
        });
        await context.SaveChangesAsync();
        var authorization = new QueueResourceAuthorizationService(context);
        string actorSubject = CalibrationOwnerId.ToString();
        (await authorization.CanActorAccessJobAsync(
            actorSubject,
            fixture.JobId,
            PrinterGroupAccessLevel.Submit)).Should().BeTrue();
        (await authorization.CanActorAccessPrinterAsync(
            actorSubject,
            fixture.PrinterId,
            PrinterGroupAccessLevel.Submit)).Should().BeTrue();
        PrintJob scheduledJob = await context.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        (await authorization.CanActorAccessProjectAsync(
            actorSubject,
            scheduledJob.CalibrationProjectId!.Value)).Should().BeTrue();

        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobAsync(
                fixture.JobId.ToString(),
                CalibrationOwnerId.ToString(),
                null,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueuedPrintJobDto
            {
                Id = fixture.JobId.ToString(),
                DispatchResult = new DispatchAttemptResultDto
                {
                    Outcome = DispatchAttemptOutcome.Rejected,
                    ErrorCode = "printer_busy_database",
                    ErrorDetail = "The printer is already owned.",
                },
            });
        var scheduler = new JobSchedulingService(
            context,
            NullLogger<JobSchedulingService>.Instance,
            management.Object,
            authorization);

        await scheduler.TriggerScheduledJobsAsync();

        JobExecution execution = await context.JobExecutions.SingleAsync();
        execution.Status.Should().Be("Rejected");
        execution.Message.Should().Be("The scheduled start was not accepted.");
        management.Verify(service => service.DispatchJobAsync(
            fixture.JobId.ToString(),
            CalibrationOwnerId.ToString(),
            null,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("stable")]
    [InlineData("completed")]
    [InlineData("before")]
    [InlineData("status")]
    [InlineData("detail")]
    [InlineData("reverted")]
    [InlineData("accept-write")]
    [InlineData("reject-write")]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_ResponseLost_CannotCombineDifferentHistorySources(string edit)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        const string uid = "reused-provider-id";
        (await claims.RecordBackendAcceptedAsync(attemptId, uid)).Should().BeTrue();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("response lost"));
        PrintJob job = await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        await CreateManagementService(db, printers.Object).CancelJobAsync(
            job.Id.ToString(), "operator-1", Convert.ToBase64String(job.RowVersion!));
        await ProcessControlCommandsAsync(printers.Object);

        async Task AgeReceiptAsync()
        {
            await using AppDbContext age = CreateContext();
            (await age.QueueDispatchOutbox.SingleAsync(o => o.EventType == BackendControlCommandConsumerService.EventType))
                .LastAttemptedAtUtc = DateTime.UtcNow.AddHours(-1);
            await age.SaveChangesAsync();
        }

        async Task RepointAsync()
        {
            await using AppDbContext source = CreateContext();
            Printer target = await source.Printers.SingleAsync();
            target.BackendPort++;
            await source.SaveChangesAsync();
            if (edit == "reverted")
            {
                target.BackendPort--;
                await source.SaveChangesAsync();
            }
        }

        var race = new AbortRaceInterceptor();
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (edit == "status")
                {
                    await RepointAsync();
                }

                return new PrinterStatusDto(fixture.PrinterId, true, "idle");
            });
        printers.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, uid, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                if (edit is "detail" or "reverted")
                {
                    await RepointAsync();
                }
                else if (edit is "accept-write" or "reject-write")
                {
                    race.BeforeHistoryProtection = RepointAsync;
                }

                return new HistoryJob { JobId = uid, Status = edit is "completed" or "reject-write" ? "completed" : "cancelled" };
            });
        await using ServiceProvider services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString).AddInterceptors(race))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        using var worker = new BackendControlCommandConsumerService(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance);
        await AgeReceiptAsync();
        if (edit == "before")
        {
            await RepointAsync();
        }

        await worker.RecoverStaleLeasesAsync(default);
        if (edit == "status")
        {
            QueueDispatchOutbox pending = await db.QueueDispatchOutbox.AsNoTracking()
                .SingleAsync(o => o.EventType == BackendControlCommandConsumerService.EventType);
            pending.Status.Should().Be(QueueOutboxEventStatus.Processing);
            pending.FailureCode.Should().Be("backend_control_unknown");
            await AgeReceiptAsync();
            await worker.RecoverStaleLeasesAsync(default);
        }

        await worker.ProcessPendingAsync(default);
        race.BeforeHistoryProtection.Should().BeNull();
        await using AppDbContext check = CreateContext();
        PrinterDispatchState state = await check.PrinterDispatchStates.SingleAsync();
        QueueDispatchOutbox receipt = await check.QueueDispatchOutbox.SingleAsync(o => o.EventType == BackendControlCommandConsumerService.EventType);
        bool cancelled = edit == "stable";
        (await check.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(cancelled ? PrintJobStatus.Cancelled : PrintJobStatus.Printing);
        state.ActiveDispatchAttemptId.Should().Be(cancelled ? null : attemptId);
        state.PhysicalControlCommandId.Should().Be(edit is "stable" or "completed" ? null : receipt.Id);
        receipt.FailureCode.Should().Be(edit switch
        {
            "stable" => null,
            "completed" => "control_not_applied",
            _ => "manual_control_reconciliation_required",
        });

        printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), edit == "before" ? Times.Never : Times.Once);
        printers.Verify(p => p.GetHistoryJobAsync(fixture.PrinterId, uid, It.IsAny<CancellationToken>()), edit is "before" or "status" ? Times.Never : Times.Once);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Cancel, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_ResponseLost_IsSingleFlightAndEventuallyRequiresManualReview()
    {
        Fixture fixture;
        DispatchClaimResult claim;
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.ExecuteControlAsync(
                It.IsAny<Guid>(),
                BackendControlOperation.Cancel,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("response lost"));
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            claim = await claimService.AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
            await claimService.RecordBackendAcceptedAsync(
                claim.Attempt!.Id,
                claim.Attempt.BackendFileName);
            PrintJob job = await seed.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            await CreateManagementService(seed, printers.Object).CancelJobAsync(
                fixture.JobId.ToString(),
                "operator-1",
                Convert.ToBase64String(job.RowVersion!));
        }

        await ProcessControlCommandsAsync(printers.Object);
        await ProcessControlCommandsAsync(printers.Object);
        await using (AppDbContext duplicateContext = CreateContext())
        {
            PrintJob activeJob = await duplicateContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Func<Task> duplicate = async () => await CreateManagementService(
                    duplicateContext,
                    printers.Object)
                .CancelJobAsync(
                    fixture.JobId.ToString(),
                    "operator-1",
                    Convert.ToBase64String(activeJob.RowVersion!));
            await duplicate.Should().ThrowAsync<QueueSemanticConflictException>(
                "an unresolved hardware command must never be sent again blindly");
        }

        await using (AppDbContext callbackContext = CreateContext())
        {
            bool marked = await CreateCompletionService(callbackContext)
                .MarkCurrentJobAsCompletedAsync(
                    fixture.PrinterId,
                    "idle",
                    new PrinterTerminalObservation(claim.Attempt!.BackendFileName));
            marked.Should().BeFalse(
                "generic terminal callbacks must defer to exact control reconciliation");
        }

        await using (AppDbContext ageContext = CreateContext())
        {
            QueueDispatchOutbox command = await ageContext.QueueDispatchOutbox.SingleAsync(
                candidate => candidate.EventType ==
                    BackendControlCommandConsumerService.EventType);
            command.LastAttemptedAtUtc = DateTime.UtcNow.AddHours(-1);
            await ageContext.SaveChangesAsync();
        }

        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "printing",
                JobName: claim.Attempt!.BackendFileName,
                FileName: claim.Attempt.BackendFileName));
        await ReconcileControlCommandsAsync(printers.Object);

        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            BackendControlOperation.Cancel,
            It.IsAny<CancellationToken>()), Times.Once);
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox persisted = await verify.QueueDispatchOutbox.SingleAsync(
            candidate => candidate.EventType ==
                BackendControlCommandConsumerService.EventType);
        PrintJob active = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        persisted.Status.Should().Be(QueueOutboxEventStatus.Processing);
        persisted.FailureCode.Should().Be("backend_control_unknown");
        active.Status.Should().Be(PrintJobStatus.Printing);

        await using (AppDbContext manualAgeContext = CreateContext())
        {
            QueueDispatchOutbox command = await manualAgeContext.QueueDispatchOutbox.SingleAsync(
                candidate => candidate.EventType ==
                    BackendControlCommandConsumerService.EventType);
            command.CreatedAtUtc = DateTime.UtcNow.AddHours(-25);
            command.LastAttemptedAtUtc = DateTime.UtcNow.AddHours(-1);
            await manualAgeContext.SaveChangesAsync();
        }

        await ReconcileControlCommandsAsync(printers.Object);
        await using AppDbContext manualVerify = CreateContext();
        QueueDispatchOutbox unresolved = await manualVerify.QueueDispatchOutbox.SingleAsync(
            candidate => candidate.EventType ==
                BackendControlCommandConsumerService.EventType);
        PrinterDispatchState fencedState = await manualVerify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        unresolved.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        unresolved.FailureCode.Should().Be("manual_control_reconciliation_required");
        fencedState.ActiveDispatchAttemptId.Should().Be(claim.Attempt!.Id);
        printers.Verify(service => service.ExecuteControlAsync(
            fixture.PrinterId,
            BackendControlOperation.Cancel,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_IndeterminateStart_RequiresOperatorRecoveryThenCancels()
    {
        Fixture fixture;
        Guid attemptId;
        string printerName;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimResult claim = await CreateClaim(
                    seed,
                    DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
                .AcquireClaimAsync(new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            QueueDispatchAttempt attempt = await seed.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId);
            attempt.Outcome = DispatchAttemptOutcome.Unknown;
            attempt.RequiresReconciliation = true;
            attempt.BackendCallPhase = DispatchBackendCallPhase.AwaitingReconciliation;
            attempt.BackendSenderSettledAtUtc = DateTime.UtcNow;
            await seed.SaveChangesAsync();
            printerName = await seed.Printers
                .Where(printer => printer.Id == fixture.PrinterId)
                .Select(printer => printer.Name)
                .SingleAsync();
        }

        await using (AppDbContext cancelContext = CreateContext())
        {
            PrintJob job = await cancelContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Func<Task> cancel = async () => await CreateManagementService(cancelContext)
                .CancelJobAsync(
                    fixture.JobId.ToString(),
                    "operator-1",
                    Convert.ToBase64String(job.RowVersion!));
            QueueDispatchReconciliationRequiredException error =
                (await cancel.Should().ThrowAsync<QueueDispatchReconciliationRequiredException>(
                    "a cancel queued behind an indeterminate start barrier can never run"))
                .Which;
            error.JobId.Should().Be(fixture.JobId);
            error.PrinterId.Should().Be(fixture.PrinterId);
            error.PrinterName.Should().Be(printerName);
            error.DispatchAttemptId.Should().Be(attemptId);
        }

        await using (AppDbContext noCommand = CreateContext())
        {
            (await noCommand.QueueDispatchOutbox.AnyAsync(
                    command => command.EventType == BackendControlCommandConsumerService.EventType))
                .Should().BeFalse("the rejected cancel must not persist a doomed control command");
        }

        await using (AppDbContext recoverContext = CreateContext())
        {
            PrinterDispatchState state = await recoverContext.PrinterDispatchStates
                .AsNoTracking()
                .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
            QueueDispatchAttempt attempt = await recoverContext.QueueDispatchAttempts
                .AsNoTracking()
                .SingleAsync(candidate => candidate.Id == attemptId);
            DispatchRecoveryResult recovered = await new DispatchRecoveryService(
                    recoverContext,
                    new DbOutboxSequenceAllocator(),
                    Options.Create(new DispatchEscalationOptions()),
                    TimeProvider.System,
                    NullLogger<DispatchRecoveryService>.Instance)
                .RecoverAsync(
                    fixture.PrinterId,
                    "operator-1",
                    state.Revision,
                    RevisionETag.EncodeQuoted(state.Revision),
                    "recover-then-cancel",
                    new DispatchRecoveryRequest
                    {
                        DispatchAttemptId = attemptId,
                        ClaimRevision = attempt.Revision,
                        PhysicalCheckConfirmed = true,
                        SenderIsolationConfirmed = false,
                    },
                    null,
                    CancellationToken.None);
            recovered.StatusCode.Should().Be(StatusCodes.Status200OK, recovered.BodyJson);
        }

        await using (AppDbContext finalCancel = CreateContext())
        {
            PrintJob job = await finalCancel.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            job.Status.Should().Be(PrintJobStatus.Queued);
            await CreateManagementService(finalCancel).CancelJobAsync(
                fixture.JobId.ToString(),
                "operator-1",
                Convert.ToBase64String(job.RowVersion!));
        }

        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId))
            .Status.Should().Be(PrintJobStatus.Cancelled);
        (await verify.QueueDispatchOutbox.AnyAsync(
                command => command.EventType == BackendControlCommandConsumerService.EventType))
            .Should().BeFalse("cancelling a released, queued job needs no hardware command");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task Cancel_AfterDeadLetteredControl_OnlyHardwareUnknownBlocksReissue(
        bool barrierTimeout)
    {
        Fixture fixture;
        Guid attemptId;
        Guid deadLetterId = Guid.NewGuid();
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
            DispatchClaimService claimService = CreateClaim(
                seed,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claimService.AcquireClaimAsync(
                new DispatchClaimRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "Manual",
                    fixture.AckKey,
                    null,
                    null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            await claimService.RecordBackendAcceptedAsync(
                attemptId,
                claim.Attempt.BackendFileName);
            await using var transaction = await seed.Database.BeginTransactionAsync();
            seed.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = deadLetterId,
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = fixture.JobId,
                PrinterId = fixture.PrinterId,
                AttemptId = attemptId,
                EventType = BackendControlCommandConsumerService.EventType,
                SchemaVersion = "1",
                PayloadJson = "{}",
                Status = QueueOutboxEventStatus.DeadLettered,
                FailureCode = barrierTimeout
                    ? BackendControlCommandConsumerService.BarrierTimeoutFailureCode
                    : "manual_control_reconciliation_required",
                CreatedAtUtc = DateTime.UtcNow,
            });
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await using (AppDbContext cancelContext = CreateContext())
        {
            PrintJob job = await cancelContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Func<Task> cancel = async () => await CreateManagementService(cancelContext)
                .CancelJobAsync(
                    fixture.JobId.ToString(),
                    "operator-1",
                    Convert.ToBase64String(job.RowVersion!));
            if (barrierTimeout)
            {
                await cancel.Should().NotThrowAsync(
                    "a command that timed out behind the start barrier never reached hardware");
            }
            else
            {
                (await cancel.Should().ThrowAsync<QueueSemanticConflictException>(
                        "an unresolved hardware command must never be sent again blindly"))
                    .Which.Should().NotBeOfType<QueueDispatchReconciliationRequiredException>();
            }
        }

        await using AppDbContext verify = CreateContext();
        (await verify.QueueDispatchOutbox.CountAsync(command =>
                command.EventType == BackendControlCommandConsumerService.EventType &&
                command.AttemptId == attemptId &&
                command.Id != deadLetterId &&
                command.Status == QueueOutboxEventStatus.Pending))
            .Should().Be(barrierTimeout ? 1 : 0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task StartPath_Claim_RejectsStaleIfMatchWithPreconditionFailure()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                ExpectedJobRowVersion: Guid.NewGuid().ToByteArray(),
                ExpectedDispatchStateRowVersion: null));

        result.Success.Should().BeFalse();
        result.IsPreconditionFailure.Should().BeTrue("a stale If-Match maps to 412, not 409");
        result.ErrorCode.Should().Be("job_revision_conflict");
        ctx.ChangeTracker.Clear();
        (await ctx.PrintJobs.FindAsync(fixture.JobId))!.Status
            .Should().Be(PrintJobStatus.Assigned);
        (await ctx.PrinterDispatchStates.FindAsync(fixture.PrinterId))!
            .ActiveDispatchAttemptId.Should().BeNull();
        (await ctx.QueueDispatchAttempts.CountAsync(attempt =>
            attempt.PrintJobId == fixture.JobId)).Should().Be(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task DispatchRoute_TwoMatchingIfMatchRequests_LoserReturns412WithBothEtags()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-dispatch-etag-race-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            byte[] initialJobRevision;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedStandardJobAsync(seed);
                PrintJob job = await seed.PrintJobs.SingleAsync(
                    candidate => candidate.Id == fixture.JobId);
                initialJobRevision = job.RowVersion!.ToArray();
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    candidate => candidate.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
            }

            var backendEntered = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseBackend = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var printers = new Mock<IPrintersService>();
            printers.Setup(service => service.UploadAndStartPrintAsync(
                    fixture.PrinterId,
                    It.IsAny<string>(),
                    It.IsAny<Stream>(),
                    It.IsAny<IProgress<UploadAndPrintStage>?>(),
                    It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    backendEntered.TrySetResult(true);
#pragma warning disable VSTHRD003 // releaseBackend is a TaskCompletionSource this test controls to hold the mocked upload/print call open; not a foreign/UI-thread task.
                    await releaseBackend.Task;
#pragma warning restore VSTHRD003
                    return UploadAndPrintResult.Ok("dispatch-etag-winner");
                });
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);

            await using AppDbContext firstContext = CreateContext();
            await using AppDbContext secondContext = CreateContext();
            PrintJobManagementService firstManagement = CreateManagementService(
                firstContext,
                printers.Object,
                storage.Object,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            PrintJobManagementService secondManagement = CreateManagementService(
                secondContext,
                printers.Object,
                storage.Object,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            JobQueueController firstController = CreateJobQueueController(
                firstManagement,
                Mock.Of<IBedClearAcknowledgementService>(),
                firstContext);
            JobQueueController secondController = CreateJobQueueController(
                secondManagement,
                Mock.Of<IBedClearAcknowledgementService>(),
                secondContext);
            string initialEtag = Convert.ToBase64String(initialJobRevision);
            firstController.Request.Headers.IfMatch = $"\"{initialEtag}\"";
            secondController.Request.Headers.IfMatch = $"\"{initialEtag}\"";

            Task<IActionResult> winnerTask =
                firstController.DispatchJobAsync(fixture.JobId);
            await backendEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            IActionResult loser = await secondController.DispatchJobAsync(fixture.JobId);

            ObjectResult conflict = loser.Should().BeOfType<ObjectResult>().Subject;
            conflict.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
            string? jobEtag = ReadResponseProperty(conflict, "jobETag");
            string? dispatchEtag = ReadResponseProperty(conflict, "dispatchStateETag");
            jobEtag.Should().NotBeNullOrWhiteSpace();
            dispatchEtag.Should().NotBeNullOrWhiteSpace();
            await using (AppDbContext conflictState = CreateContext())
            {
                PrintJob currentJob = await conflictState.PrintJobs.SingleAsync(
                    candidate => candidate.Id == fixture.JobId);
                PrinterDispatchState currentDispatch =
                    await conflictState.PrinterDispatchStates.SingleAsync(
                        candidate => candidate.PrinterId == fixture.PrinterId);
                jobEtag.Should().Be(Convert.ToBase64String(currentJob.RowVersion!));
                dispatchEtag.Should().Be(
                    Convert.ToBase64String(currentDispatch.RowVersion!));
            }

            releaseBackend.TrySetResult(true);
            IActionResult winner = await winnerTask;
            winner.Should().BeAssignableTo<ObjectResult>();
            printers.Verify(service => service.UploadAndStartPrintAsync(
                fixture.PrinterId,
                It.IsAny<string>(),
                It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(),
                It.IsAny<CancellationToken>()), Times.Once);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task DispatchToRoute_StaleIfMatch_Returns412WithBothCurrentEtags()
    {
        Fixture fixture;
        byte[] staleJobRevision;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedStandardJobAsync(seed);
            PrintJob job = await seed.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            staleJobRevision = job.RowVersion!.ToArray();
            job.Priority = (int)PrintJobPriority.High;
            job.UpdatedAt = DateTime.UtcNow;
            await seed.SaveChangesAsync();
        }

        await using AppDbContext context = CreateContext();
        PrintJob currentJob = await context.PrintJobs.AsNoTracking().SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState currentDispatch = await context.PrinterDispatchStates
            .AsNoTracking()
            .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
        var scorer = new Mock<IDispatchScorer>();
        scorer.Setup(service => service.ScorePrintersForJobAsync(
                fixture.JobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new DispatchScore(
                    fixture.PrinterId,
                    "printer",
                    100,
                    [],
                    Eliminated: false,
                    []),
            ]);
        var dispatch = new JobDispatchService(
            scorer.Object,
            Mock.Of<IBedClearConfirmedDispatchScorer>(MockBehavior.Strict),
            Mock.Of<IPrintJobManagementService>(),
            Mock.Of<ISpoolmanService>(),
            context,
            NullLogger<JobDispatchService>.Instance,
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster>(),
            Mock.Of<Farm.Infrastructure.Services.PartsInventory.IPartOutputSnapshotService>());
        JobQueueController controller = CreateJobQueueController(
            Mock.Of<IPrintJobManagementService>(),
            Mock.Of<IBedClearAcknowledgementService>(),
            context,
            dispatch);
        controller.Request.Headers.IfMatch =
            $"\"{Convert.ToBase64String(staleJobRevision)}\"";

        IActionResult result = await controller.DispatchToAsync(
            fixture.JobId,
            new DispatchJobDto { PrinterId = fixture.PrinterId });

        ObjectResult conflict = result.Should().BeOfType<ObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        ReadResponseProperty(conflict, "jobETag").Should().Be(
            Convert.ToBase64String(currentJob.RowVersion!));
        ReadResponseProperty(conflict, "dispatchStateETag").Should().Be(
            Convert.ToBase64String(currentDispatch.RowVersion!));
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task DispatchToRoute_FinalSaveRace_LoserReturns412WithCommittedEtags()
    {
        Fixture fixture;
        byte[] initialJobRevision;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedStandardJobAsync(seed);
            await SetPrimaryToolheadSpoolAsync(seed, fixture.PrinterId, 123);
            await seed.SaveChangesAsync();
            PrintJob job = await seed.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            initialJobRevision = job.RowVersion!.ToArray();
        }

        var scorer = new Mock<IDispatchScorer>();
        scorer.Setup(service => service.ScorePrintersForJobAsync(
                fixture.JobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new DispatchScore(
                    fixture.PrinterId,
                    "printer",
                    100,
                    [],
                    Eliminated: false,
                    []),
            ]);
        var winnerEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var loserEntered = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWinner = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLoser = new TaskCompletionSource<bool>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var winnerSpoolman = new Mock<ISpoolmanService>();
        winnerSpoolman.Setup(service => service.GetSpoolByIdAsync(
                123,
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                winnerEntered.TrySetResult(true);
#pragma warning disable VSTHRD003 // releaseWinner is a TaskCompletionSource this test controls to hold the mocked spool lookup open; not a foreign/UI-thread task.
                await releaseWinner.Task;
#pragma warning restore VSTHRD003
                return (SpoolmanSpoolDto?)null;
            });
        var loserSpoolman = new Mock<ISpoolmanService>();
        loserSpoolman.Setup(service => service.GetSpoolByIdAsync(
                123,
                It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                loserEntered.TrySetResult(true);
#pragma warning disable VSTHRD003 // releaseLoser is a TaskCompletionSource this test controls to hold the mocked spool lookup open; not a foreign/UI-thread task.
                await releaseLoser.Task;
#pragma warning restore VSTHRD003
                return (SpoolmanSpoolDto?)null;
            });
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobAsync(
                fixture.JobId.ToString(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QueuedPrintJobDto
            {
                Id = fixture.JobId.ToString(),
            });
        await using AppDbContext winnerContext = CreateContext();
        await using AppDbContext loserContext = CreateContext();
        var winnerDispatch = new JobDispatchService(
            scorer.Object,
            Mock.Of<IBedClearConfirmedDispatchScorer>(MockBehavior.Strict),
            management.Object,
            winnerSpoolman.Object,
            winnerContext,
            NullLogger<JobDispatchService>.Instance,
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster>(),
            Mock.Of<Farm.Infrastructure.Services.PartsInventory.IPartOutputSnapshotService>());
        var loserDispatch = new JobDispatchService(
            scorer.Object,
            Mock.Of<IBedClearConfirmedDispatchScorer>(MockBehavior.Strict),
            management.Object,
            loserSpoolman.Object,
            loserContext,
            NullLogger<JobDispatchService>.Instance,
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster>(),
            Mock.Of<Farm.Infrastructure.Services.PartsInventory.IPartOutputSnapshotService>());
        JobQueueController winnerController = CreateJobQueueController(
            management.Object,
            Mock.Of<IBedClearAcknowledgementService>(),
            winnerContext,
            winnerDispatch);
        JobQueueController loserController = CreateJobQueueController(
            management.Object,
            Mock.Of<IBedClearAcknowledgementService>(),
            loserContext,
            loserDispatch);
        string initialEtag = Convert.ToBase64String(initialJobRevision);
        winnerController.Request.Headers.IfMatch = $"\"{initialEtag}\"";
        loserController.Request.Headers.IfMatch = $"\"{initialEtag}\"";

        Task<IActionResult> winnerTask = winnerController.DispatchToAsync(
            fixture.JobId,
            new DispatchJobDto { PrinterId = fixture.PrinterId });
        Task<IActionResult> loserTask = loserController.DispatchToAsync(
            fixture.JobId,
            new DispatchJobDto { PrinterId = fixture.PrinterId });
        await Task.WhenAll(
            winnerEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)),
            loserEntered.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        releaseWinner.TrySetResult(true);
        IActionResult winner = await winnerTask;
        winner.Should().BeAssignableTo<ObjectResult>();
        releaseLoser.TrySetResult(true);
        IActionResult loser = await loserTask;

        ObjectResult conflict = loser.Should().BeOfType<ObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        await using AppDbContext committed = CreateContext();
        PrintJob committedJob = await committed.PrintJobs.AsNoTracking().SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState committedDispatch =
            await committed.PrinterDispatchStates.AsNoTracking().SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
        ReadResponseProperty(conflict, "jobETag").Should().Be(
            Convert.ToBase64String(committedJob.RowVersion!));
        ReadResponseProperty(conflict, "dispatchStateETag").Should().Be(
            Convert.ToBase64String(committedDispatch.RowVersion!));
        management.Verify(service => service.DispatchJobAsync(
            fixture.JobId.ToString(),
            It.IsAny<string>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task AcknowledgeAndStartRoute_TwoMatchingEtags_LoserReturns412WithBothEtags(bool failEvidence)
    {
        Fixture fixture;
        byte[] initialJobRevision;
        byte[] initialDispatchRevision;
        long printerRevision;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: false);
            PrintJob job = await seed.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Printer printer = await seed.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            PrinterDispatchState state = await seed.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
            initialJobRevision = job.RowVersion!.ToArray();
            initialDispatchRevision = state.RowVersion!.ToArray();
            printerRevision = printer.ConfigurationRevision;
            if (failEvidence)
            {
                await seed.Database.ExecuteSqlRawAsync(
                    """
                    CREATE TRIGGER fail_bed_clear_evidence BEFORE INSERT ON BedClearEvaluations
                    BEGIN SELECT RAISE(FAIL, 'Injected shadow evidence failure'); END;
                    """);
            }
        }

        await using AppDbContext winnerContext = CreateContext();
        await using AppDbContext loserContext = CreateContext();
        _ = await winnerContext.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        _ = await winnerContext.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        _ = await loserContext.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        _ = await loserContext.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);

        JobQueueController winnerController = CreateJobQueueController(
            Mock.Of<IPrintJobManagementService>(),
            CreateBedClearAcknowledgementService(winnerContext, fixture.PrinterId),
            winnerContext);
        JobQueueController loserController = CreateJobQueueController(
            Mock.Of<IPrintJobManagementService>(),
            CreateBedClearAcknowledgementService(loserContext, fixture.PrinterId),
            loserContext);
        SetAcknowledgementHeaders(
            winnerController,
            initialJobRevision,
            initialDispatchRevision,
            "ack-etag-winner");
        SetAcknowledgementHeaders(
            loserController,
            initialJobRevision,
            initialDispatchRevision,
            "ack-etag-loser");
        var request = new AcknowledgeBedClearRequestDto
        {
            PrinterId = fixture.PrinterId,
            ExpectedPrinterConfigRevision = printerRevision,
        };

        IActionResult winner = await winnerController.AcknowledgeBedClearAndStartAsync(
            fixture.JobId,
            request,
            CancellationToken.None);
        IActionResult loser = await loserController.AcknowledgeBedClearAndStartAsync(
            fixture.JobId,
            request,
            CancellationToken.None);

        winner.Should().BeOfType<ObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        ObjectResult conflict = loser.Should().BeOfType<ObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        string? jobEtag = ReadResponseProperty(conflict, "jobETag");
        string? dispatchEtag = ReadResponseProperty(conflict, "dispatchStateETag");
        jobEtag.Should().NotBeNullOrWhiteSpace();
        dispatchEtag.Should().NotBeNullOrWhiteSpace();
        await using AppDbContext verify = CreateContext();
        PrintJob currentJob = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState currentDispatch =
            await verify.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
        jobEtag.Should().Be(Convert.ToBase64String(currentJob.RowVersion!));
        dispatchEtag.Should().Be(Convert.ToBase64String(currentDispatch.RowVersion!));
        (await verify.BedClearCommandRecords.CountAsync()).Should().Be(1);
        BedClearCommandRecord command = await verify.BedClearCommandRecords.SingleAsync();
        (await verify.QueueDispatchOutbox.AnyAsync(
            candidate => candidate.Id == command.OutboxEventId)).Should().BeTrue();
        currentDispatch.AcknowledgedJobId.Should().Be(fixture.JobId);
        if (failEvidence)
        {
            (await verify.BedClearEvaluations.CountAsync()).Should().Be(0);
            winnerContext.ChangeTracker.Entries<BedClearEvaluation>().Should().BeEmpty();
            return;
        }

        BedClearEvaluation evaluation = await verify.BedClearEvaluations.SingleAsync();
        evaluation.SourceAcknowledgementId.Should().Be(
            (await verify.BedClearCommandRecords.SingleAsync()).Id);
        evaluation.PrinterId.Should().Be(fixture.PrinterId);
        evaluation.PrintJobId.Should().Be(fixture.JobId);
        // The fixture printer has no linked camera, so the confirmation is recorded without capture.
        evaluation.State.Should().Be(BedClearEvaluationState.Complete);
        evaluation.ReasonCode.Should().Be(BedClearEvaluationReasons.NoCameraAttached);
        evaluation.Verdict.Should().Be(BedClearDetectorVerdict.Unknown);
        evaluation.Score.Should().BeNull();
        evaluation.IsActiveReference.Should().BeFalse();
    }

    // =========================================================================
    // Hard filament gate
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task FilamentGate_RejectsClaimWhenPinnedSpoolIsNoLongerLoaded()
    {
        await using AppDbContext seed = CreateContext();
        // The pinned-spool filament gate only applies to FilamentCalibration jobs
        // (DispatchClaimService.cs), so this fixture must keep that job kind.
        Fixture fixture = await SeedCalibrationAsync(
            seed, withAck: true, jobKind: JobKind.FilamentCalibration);

        await using AppDbContext swap = CreateContext();
        await SetPrimaryToolheadSpoolAsync(swap, fixture.PrinterId, SpoolId + 1); // operator swapped the spool
        Spool pinnedSpool = await swap.Spools.SingleAsync(
            spool => spool.AssignedPrinterId == fixture.PrinterId);
        pinnedSpool.InUse = false;
        pinnedSpool.AssignedPrinterId = null;
        await swap.SaveChangesAsync();

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));

        // Post-#1989/D3b: any FilamentCalibration claim now fails unconditionally
        // via EvaluatePersistedCalibrationInputsAsync *before* EvaluatePinnedSpoolAsync
        // is ever reached (DispatchClaimService.AcquireClaimAsync, lines ~275-291), so
        // the pinned-spool-mismatch gate this test used to exercise is now
        // unreachable for calibration jobs. See issue #1990.
        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("calibration_dispatch_unavailable");

        await using AppDbContext verify = CreateContext();
        QueueOperationAudit denial = await verify.QueueOperationAudits
            .SingleAsync(a => a.PrintJobId == fixture.JobId && a.Outcome == QueueAuditOutcomes.Denied);
        denial.ReasonCode.Should().Be("calibration_dispatch_unavailable");
        PrinterDispatchState dispatchState = await verify.PrinterDispatchStates
            .SingleAsync(state => state.PrinterId == fixture.PrinterId);
        dispatchState.AcknowledgedJobId.Should().Be(
            fixture.JobId,
            "a failed safety gate must not consume the acknowledgement");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_WithoutMappedSpool_CalibrationIsNotFilamentBlocked()
    {
        Fixture fixture;
        Guid spoolId;
        await using (AppDbContext seed = CreateContext())
        {
            // Calibration no longer requires a mapped spool (#3947): unmapping the spool
            // must not produce a FilamentCheckFailed block.
            fixture = await SeedCalibrationAsync(
                seed, withAck: false, jobKind: JobKind.FilamentCalibration);
            Spool spool = await seed.Spools.SingleAsync(
                candidate => candidate.AssignedPrinterId == fixture.PrinterId);
            spoolId = spool.Id;
            await SetPrimaryToolheadSpoolAsync(seed, fixture.PrinterId, SpoolId + 1);
            spool.InUse = false;
            spool.AssignedPrinterId = null;
            await seed.SaveChangesAsync();
        }

        await using (AppDbContext blockedContext = CreateContext())
        {
            PrintJob job = await blockedContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Printer printer = await blockedContext.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            PrinterDispatchState state =
                await blockedContext.PrinterDispatchStates.SingleAsync(
                    candidate => candidate.PrinterId == fixture.PrinterId);
            BedClearAcknowledgementService acknowledgement =
                CreateBedClearAcknowledgementService(blockedContext, fixture.PrinterId);
            JobQueueController controller = CreateJobQueueController(
                Mock.Of<IPrintJobManagementService>(),
                acknowledgement,
                blockedContext);
            SetAcknowledgementHeaders(
                controller,
                job.RowVersion!,
                state.RowVersion!,
                "filament-blocked");

            IActionResult first = await controller.AcknowledgeBedClearAndStartAsync(
                fixture.JobId,
                new AcknowledgeBedClearRequestDto
                {
                    PrinterId = fixture.PrinterId,
                    ExpectedPrinterConfigRevision = printer.ConfigurationRevision,
                },
                CancellationToken.None);

            ObjectResult response = first.Should().BeAssignableTo<ObjectResult>().Subject;
            response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        }

        await using (AppDbContext blockedVerify = CreateContext())
        {
            PrintJob blockedJob = await blockedVerify.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            PrinterDispatchState blockedState =
                await blockedVerify.PrinterDispatchStates.SingleAsync(
                    candidate => candidate.PrinterId == fixture.PrinterId);
            blockedJob.BlockedReasonCode.Should().Be(
                JobBlockedReasonCode.HardCompatibilityFailure,
                "an unmapped spool no longer blocks calibration (#3947); only the "
                + "unconditional calibration-dispatch-unavailable gate rejects it");
            blockedState.AcknowledgedJobId.Should().BeNull();
            (await blockedVerify.BedClearCommandRecords.CountAsync()).Should().Be(0);
        }

        await using (AppDbContext correction = CreateContext())
        {
            Spool spool = await correction.Spools.SingleAsync(
                candidate => candidate.Id == spoolId);
            await SetPrimaryToolheadSpoolAsync(correction, fixture.PrinterId, SpoolId);
            spool.InUse = true;
            spool.AssignedPrinterId = fixture.PrinterId;
            await correction.SaveChangesAsync();
        }

        // #1989 (D3b): correcting the mutable filament block used to let the second
        // acknowledgement clear it and succeed (202). Calibration dispatch is now
        // unconditionally unavailable (see EvaluatePersistedCalibrationInputsAsync),
        // so the second attempt still fails - just for a different, calibration-only
        // reason - instead of ever reaching a successful 202.
        await using (AppDbContext correctedContext = CreateContext())
        {
            PrintJob job = await correctedContext.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            Printer printer = await correctedContext.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            PrinterDispatchState state =
                await correctedContext.PrinterDispatchStates.SingleAsync(
                    candidate => candidate.PrinterId == fixture.PrinterId);
            BedClearAcknowledgementService acknowledgement =
                CreateBedClearAcknowledgementService(correctedContext, fixture.PrinterId);
            JobQueueController controller = CreateJobQueueController(
                Mock.Of<IPrintJobManagementService>(),
                acknowledgement,
                correctedContext);
            SetAcknowledgementHeaders(
                controller,
                job.RowVersion!,
                state.RowVersion!,
                "filament-corrected");

            IActionResult second = await controller.AcknowledgeBedClearAndStartAsync(
                fixture.JobId,
                new AcknowledgeBedClearRequestDto
                {
                    PrinterId = fixture.PrinterId,
                    ExpectedPrinterConfigRevision = printer.ConfigurationRevision,
                },
                CancellationToken.None);

            ObjectResult response = second.Should().BeAssignableTo<ObjectResult>().Subject;
            response.StatusCode.Should().Be(StatusCodes.Status422UnprocessableEntity);
        }

        await using AppDbContext verify = CreateContext();
        PrinterDispatchState persistedState =
            await verify.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
        persistedState.AcknowledgedJobId.Should().BeNull();
        (await verify.BedClearCommandRecords.CountAsync()).Should().Be(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_ImmutableProvenanceBlock_RemainsHardFailure()
    {
        await using AppDbContext context = CreateContext();
        // This test asserts the immutable-provenance-block gate that only applies to
        // FilamentCalibration jobs (BedClearAcknowledgementService.cs), so it must keep
        // the calibration job kind unlike the other fixtures in this file.
        Fixture fixture = await SeedCalibrationAsync(
            context, withAck: false, jobKind: JobKind.FilamentCalibration);
        PrintJob job = await context.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        Printer printer;
        PrinterDispatchState state;
        job.BlockedReasonCode = JobBlockedReasonCode.ContentHashMismatch;
        job.BlockedReasonJson = """{"errorCode":"content_hash_mismatch"}""";
        await context.SaveChangesAsync();

        context.ChangeTracker.Clear();
        job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        printer = await context.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        state = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        BedClearAcknowledgementService acknowledgement =
            CreateBedClearAcknowledgementService(context, fixture.PrinterId);
        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "immutable-block",
                state.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(BedClearAckOutcome.CalibrationJobIncompatible);
        job.BlockedReasonCode.Should().Be(JobBlockedReasonCode.ContentHashMismatch);
        (await context.BedClearCommandRecords.CountAsync()).Should().Be(0);
    }

    // =========================================================================
    // Concurrent queue create against the filtered unique index
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ConcurrentQueueCreate_LoserRereadsWinnerInsteadOfFailing()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationArtifactOnlyAsync(seed);

        var request = new QueuePrintJobDto
        {
            GcodeFileId = fixture.GcodeId,
            AssignedPrinterId = fixture.PrinterId,
            IdempotencyKey = "concurrent-key",
            Copies = 1,
            Priority = PrintJobPriority.High,
        };

        await using AppDbContext ctxA = CreateContext();
        await using AppDbContext ctxB = CreateContext();

        // Post-#1989/D3b: CalibrationQueueCanonicalizer.BuildAsync now unconditionally
        // rejects every calibration-lineage artifact before any row is written (the
        // PrinterConfigurationSnapshot compatibility check it depended on is gone; see
        // #1990). The "loser rereads winner" unique-index race this test used to exercise
        // is therefore unreachable for calibration jobs: both concurrent producers must
        // fail deterministically at the same pre-insert gate, and no row must ever land.
        Func<Task> actA = async () => await CreateQueueService(ctxA)
            .AddJobToQueueAsync(request, CalibrationOwnerId, CancellationToken.None);
        Func<Task> actB = async () => await CreateQueueService(ctxB)
            .AddJobToQueueAsync(request, CalibrationOwnerId, CancellationToken.None);

        (await actA.Should().ThrowAsync<CalibrationQueueIncompatibleException>())
            .WithMessage("*known interim limitation*#1990*");
        (await actB.Should().ThrowAsync<CalibrationQueueIncompatibleException>())
            .WithMessage("*known interim limitation*#1990*");

        await using AppDbContext verify = CreateContext();
        (await verify.PrintJobs.CountAsync(j => j.IdempotencyKey == "concurrent-key")).Should().Be(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task QueueCreate_ServerDerivesCalibrationKindFromArtifactLineage()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationArtifactOnlyAsync(seed);

        await using AppDbContext ctx = CreateContext();

        // The client explicitly asks for Standard; the server must refuse.
        var laundered = new QueuePrintJobDto
        {
            GcodeFileId = fixture.GcodeId,
            AssignedPrinterId = fixture.PrinterId,
            JobKind = JobKind.Standard,
            IdempotencyKey = "launder-key",
            Copies = 1,
            Priority = PrintJobPriority.Normal,
        };

        Func<Task> act = async () => await CreateQueueService(ctx)
            .AddJobToQueueAsync(laundered, CalibrationOwnerId, CancellationToken.None);

        await act.Should().ThrowAsync<System.ComponentModel.DataAnnotations.ValidationException>()
            .WithMessage("*promoted calibration artifact*");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task QueueCreate_RejectsUndefinedPriority()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationArtifactOnlyAsync(seed);

        await using AppDbContext ctx = CreateContext();

        var request = new QueuePrintJobDto
        {
            GcodeFileId = fixture.GcodeId,
            AssignedPrinterId = fixture.PrinterId,
            IdempotencyKey = "prio-key",
            Copies = 1,
            Priority = (PrintJobPriority)42,
        };

        Func<Task> act = async () => await CreateQueueService(ctx)
            .AddJobToQueueAsync(request, Guid.NewGuid(), CancellationToken.None);

        await act.Should().ThrowAsync<System.ComponentModel.DataAnnotations.ValidationException>()
            .WithMessage("*not a valid PrintJobPriority*");
    }

    // =========================================================================
    // Reconciler
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_UnmatchedPrintingBackend_IsNeverClassifiedAbsent()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));

        claim.Success.Should().BeTrue(claim.ErrorDetail);

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts
            .SingleAsync(a => a.PrintJobId == fixture.JobId);

        // The persisted identity is the ONLY safe way to correlate an unmatched printing
        // backend. Without it, the reconciler would clear the lease and allow a duplicate
        // start on a printer that is physically printing.
        attempt.BackendCommandId.Should().NotBeNullOrWhiteSpace();
        attempt.BackendFileName.Should().NotBeNullOrWhiteSpace();
        attempt.PrinterConfigRevision.Should().BeGreaterThan(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_IdleAndEveryExactIdentityAbsent_ReleasesLease()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        DispatchClaimService claimService = CreateClaim(
            seed,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        claim.Attempt!.BackendJobId = "provider-history-id";
        await seed.SaveChangesAsync();
        await claimService.RecordUnknownOutcomeAsync(
            claim.Attempt.Id,
            "response lost");

        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.NotFound());
        printers.Setup(service => service.ProbeHistoryListAsync(
                fixture.PrinterId,
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryListProbeResult.Authoritative(
                new HistoryListResponse()));

        await RunReconciliationAsync(printers.Object);

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts
            .SingleAsync(candidate => candidate.Id == claim.Attempt.Id);
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        attempt.Outcome.Should().Be(DispatchAttemptOutcome.FailedBeforeStart);
        attempt.ErrorCode.Should().Be("reconciliation_absent");
        job.Status.Should().Be(PrintJobStatus.Assigned);
        state.ActiveDispatchAttemptId.Should().BeNull();
        printers.Verify(service => service.ProbeHistoryJobAsync(
            fixture.PrinterId,
            "provider-history-id",
            It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(service => service.ProbeHistoryListAsync(
            fixture.PrinterId,
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_UnrelatedExcludedEvidence_PermitsAuthoritativeAbsence(
        bool differentBackendId)
    {
        const string backendJobId = "authoritative-attempt-id";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        QueueDispatchAttempt attempt;
        await using (AppDbContext read = CreateContext())
        {
            attempt = await read.QueueDispatchAttempts
                .AsNoTracking()
                .SingleAsync(candidate => candidate.Id == attemptId);
        }

        HistoryExcludedEntryEvidence excluded = differentBackendId
            ? new HistoryExcludedEntryEvidence(
                "different-provider-id",
                attempt.BackendFileName,
                new DateTimeOffset(
                    DateTime.SpecifyKind(
                        attempt.ClaimedAtUtc,
                        DateTimeKind.Utc)).ToUnixTimeSeconds(),
                "malformed_history_entry")
            : new HistoryExcludedEntryEvidence(
                BackendJobId: null,
                Filename: string.Empty,
                StartTime: null,
                Reason: "malformed_history_entry");
        Mock<IPrintersService> printers = CreateQuiescentHistoryProbe(
            fixture.PrinterId,
            backendJobId,
            HistoryListProbeResult.Authoritative(
                new HistoryListResponse
                {
                    ExcludedEntries = [excluded],
                }));

        await RunReconciliationAsync(printers.Object);

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt reconciled =
            await verify.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId);
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state =
            await verify.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
        reconciled.Outcome.Should().Be(
            DispatchAttemptOutcome.FailedBeforeStart);
        reconciled.ErrorCode.Should().Be("reconciliation_absent");
        job.Status.Should().Be(PrintJobStatus.Assigned);
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        state.PhysicalControlCommandId.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_OneExactIdentityProbeFails_RetainsUnknownLease()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        DispatchClaimService claimService = CreateClaim(
            seed,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        claim.Attempt!.BackendJobId = "provider-history-id";
        await seed.SaveChangesAsync();
        await claimService.RecordUnknownOutcomeAsync(
            claim.Attempt.Id,
            "response lost");

        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                "provider-history-id",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Unavailable());
        printers.Setup(service => service.ProbeHistoryListAsync(
                fixture.PrinterId,
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryListProbeResult.Authoritative(
                new HistoryListResponse()));

        await RunReconciliationAsync(printers.Object);

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts
            .SingleAsync(candidate => candidate.Id == claim.Attempt.Id);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        attempt.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
        attempt.RequiresReconciliation.Should().BeTrue();
        state.ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
        printers.Verify(service => service.ProbeHistoryListAsync(
            It.IsAny<Guid>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(HistoryDetailProbeStatus.Unsupported)]
    [InlineData(HistoryDetailProbeStatus.Unavailable)]
    [InlineData(HistoryDetailProbeStatus.Error)]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_NonAuthoritativeDetailProbe_RetainsEveryFence(
        HistoryDetailProbeStatus status)
    {
        string backendJobId = $"detail-{status.ToString().ToLowerInvariant()}";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        HistoryJobProbeResult detail = status switch
        {
            HistoryDetailProbeStatus.Unsupported =>
                HistoryJobProbeResult.Unsupported(),
            HistoryDetailProbeStatus.Unavailable =>
                HistoryJobProbeResult.Unavailable(),
            _ => HistoryJobProbeResult.Error(),
        };
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(detail);

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        printers.Verify(service => service.ProbeHistoryListAsync(
            It.IsAny<Guid>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_RealPrintersServiceNullDetail_RetainsEveryFence()
    {
        const string backendJobId = "null-detail-through-service";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        var history = new Mock<ISupportsHistory>();
        history.Setup(client => client.GetHistoryJobAsync(
                It.IsAny<string>(),
                backendJobId,
                It.IsAny<PrinterCredential?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((HistoryJob?)null);
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history.Object);

        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        history.Verify(client => client.GetHistoryListAsync(
            It.IsAny<string>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<string?>(),
            It.IsAny<PrinterCredential?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_RealPrintersServiceUnavailableList_RetainsEveryFence()
    {
        const string backendJobId = "list-unavailable-through-service";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        var history = new Mock<ISupportsHistory>();
        history.Setup(client => client.GetHistoryJobAsync(
                It.IsAny<string>(),
                backendJobId,
                It.IsAny<PrinterCredential?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HistoryJobNotFoundException(backendJobId));
        history.Setup(client => client.GetHistoryListAsync(
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<PrinterCredential?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((HistoryListResponse?)null);
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history.Object);

        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_MoonrakerMalformedMatchingIdentity_RetainsEveryFence()
    {
        const string backendJobId = "moonraker-malformed-list";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.Moonraker);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        QueueDispatchAttempt attempt =
            await serviceDb.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId);
        string backendFilename = attempt.BackendFileName
            ?? attempt.BackendFileIdentity
            ?? throw new InvalidOperationException(
                "Seeded attempt must persist a backend filename.");
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath == "/server/history/job"
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonResponse(JsonSerializer.Serialize(new
                {
                    result = new
                    {
                        count = 1,
                        jobs = new[]
                        {
                            new
                            {
                                filename = backendFilename,
                                status = "completed",
                            },
                        },
                    },
                })));
        using var http = new HttpClient(handler);
        var history = new MoonrakerClient(
            http,
            NullLogger<MoonrakerClient>.Instance,
            new BackendTimeoutSettings());
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);

        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        handler.RequestPaths.Should().Contain("/server/history/list");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_OctoPrintMalformedMatchingIdentity_RetainsEveryFence()
    {
        const string backendJobId = "octoprint-malformed-list";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.OctoPrint);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        printer.Credential = new PrinterCredential { ApiKey = "test-api-key" };
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath.Contains(
                backendJobId,
                StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonResponse(JsonSerializer.Serialize(new
                {
                    success = true,
                    count = 1,
                    results = new[]
                    {
                        new { name = backendJobId, success = true },
                    },
                })));
        using var http = new HttpClient(handler);
        var history = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new BackendTimeoutSettings());
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);
        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        handler.RequestPaths.Should().Contain("/api/history");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_OctoPrintCompleteFullPage_ProvesAbsenceAndReleasesLease()
    {
        const string backendJobId = "octoprint-full-page";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.OctoPrint);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        printer.Credential = new PrinterCredential { ApiKey = "test-api-key" };
        string payload = JsonSerializer.Serialize(new
        {
            success = true,
            count = 100,
            results = Enumerable.Range(0, 100).Select(index => new
            {
                name = $"page-{index}.gcode",
                success = true,
                timestamp = 1700000000 + index,
            }),
        });
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath.Contains(
                backendJobId,
                StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonResponse(payload));
        using var http = new HttpClient(handler);
        var history = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new BackendTimeoutSettings());
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);

        await RunReconciliationAsync(service);

        await AssertAuthoritativeAbsenceReleasedAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_OctoPrint250Rows_FindsTerminalIdentityAndReleasesLease()
    {
        const string backendJobId = "octoprint-terminal-match.gcode";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.OctoPrint);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        printer.Credential = new PrinterCredential { ApiKey = "test-api-key" };
        long firstTimestamp = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds();
        var entries = Enumerable.Range(0, 250)
            .Select(index => new
            {
                name = index == 249 ? backendJobId : $"history-{index:D3}.gcode",
                success = true,
                timestamp = firstTimestamp + index,
                completionTime = firstTimestamp + index + 30,
            })
            .ToArray();
        using var handler = new HistoryAuthorityHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains(
                    backendJobId,
                    StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            int start = ReadQueryInt(request, "start");
            int limit = ReadQueryInt(request, "limit");
            return JsonResponse(JsonSerializer.Serialize(new
            {
                success = true,
                count = entries.Length,
                results = entries.Skip(start).Take(limit),
            }));
        });
        using var http = new HttpClient(handler);
        var history = new OctoPrintClient(
            http,
            NullLogger<OctoPrintClient>.Instance,
            new BackendTimeoutSettings());
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);
        await RunReconciliationAsync(service);

        await AssertReconciledTerminalAsync(
            fixture,
            attemptId,
            PrintJobStatus.Completed,
            DispatchClaimService.EventTypeJobCompleted,
            expectedFailureCode: null);
        handler.RequestPaths.Count(path => path == "/api/history").Should().Be(3);
    }

    [Theory]
    [InlineData(
        "error",
        PrintJobStatus.Failed,
        "PrintFarmer.Queue.JobFailed.v1",
        "reconciliation_failed")]
    [InlineData(
        "cancelled",
        PrintJobStatus.Cancelled,
        "PrintFarmer.Queue.JobCancelled.v1",
        "reconciliation_cancelled")]
    [InlineData(
        "klippy_shutdown",
        PrintJobStatus.Failed,
        "PrintFarmer.Queue.JobFailed.v1",
        "reconciliation_failed")]
    [InlineData(
        "stopped",
        PrintJobStatus.Cancelled,
        "PrintFarmer.Queue.JobCancelled.v1",
        "reconciliation_cancelled")]
    [InlineData(
        "klippy_disconnect",
        PrintJobStatus.Failed,
        "PrintFarmer.Queue.JobFailed.v1",
        "reconciliation_failed")]
    [InlineData(
        "server_exit",
        PrintJobStatus.Failed,
        "PrintFarmer.Queue.JobFailed.v1",
        "reconciliation_failed")]
    [InlineData(
        "interrupted",
        PrintJobStatus.Failed,
        "PrintFarmer.Queue.JobFailed.v1",
        "reconciliation_failed")]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_RealMoonrakerTerminalStatus_MapsLifecycleWithoutJobCompleted(
        string historyStatus,
        PrintJobStatus expectedStatus,
        string expectedEventType,
        string expectedFailureCode)
    {
        string backendJobId = $"moonraker-{historyStatus}";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.Moonraker);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        long startTimestamp = DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds();
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath == "/server/history/job"
                ? JsonResponse(JsonSerializer.Serialize(new
                {
                    result = new
                    {
                        job_id = backendJobId,
                        filename = "terminal-status.gcode",
                        status = historyStatus,
                        start_time = startTimestamp,
                        end_time = startTimestamp + 30,
                    },
                }))
                : throw new InvalidOperationException(
                    "A found authoritative detail must not fall back to the list."));
        using var http = new HttpClient(handler);
        var history = new MoonrakerClient(
            http,
            NullLogger<MoonrakerClient>.Instance,
            new BackendTimeoutSettings());
        HistoryJob? directHistory =
            await ((ISupportsHistory)history).GetHistoryJobAsync(
                printer.BackendUrl,
                backendJobId,
                printer.Credential,
                CancellationToken.None);
        directHistory.Should().NotBeNull();
        directHistory!.JobId.Should().Be(backendJobId);
        directHistory.Status.Should().Be(historyStatus);
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);

        await RunReconciliationAsync(service);

        await AssertReconciledTerminalAsync(
            fixture,
            attemptId,
            expectedStatus,
            expectedEventType,
            expectedFailureCode);
        handler.RequestPaths.Should().Equal(
            "/server/history/job",
            "/server/history/job");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_RealPrusaLinkStopped_MapsCancelledWithoutJobCompleted()
    {
        const string backendJobId = "prusalink-stopped";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.PrusaLink);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        long startTimestamp =
            DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds();
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath.Contains(
                backendJobId,
                StringComparison.Ordinal)
                ? JsonResponse(JsonSerializer.Serialize(new
                {
                    success = true,
                    id = backendJobId,
                    state = "STOPPED",
                    startTime = startTimestamp,
                    endTime = startTimestamp + 30,
                    job = new { file = new { name = "stopped.gcode" } },
                }))
                : throw new InvalidOperationException(
                    "A found authoritative detail must not fall back to the list."));
        using var http = new HttpClient(handler);
        var history = new PrusaLinkClient(
            http,
            NullLogger<PrusaLinkClient>.Instance);
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);

        await RunReconciliationAsync(service);

        await AssertReconciledTerminalAsync(
            fixture,
            attemptId,
            PrintJobStatus.Cancelled,
            DispatchClaimService.EventTypeJobCancelled,
            "reconciliation_cancelled");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_UnknownHistoryStatus_RemainsIndeterminate()
    {
        const string backendJobId = "future-terminal-status";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = backendJobId,
                Filename = "future.gcode",
                Status = "future_terminal_state",
                StartTime =
                    DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds(),
            }));

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_RealMoonrakerPreClaimIdentity_RetainsEveryFence()
    {
        const string backendJobId = "moonraker-old-identity";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.Moonraker);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        QueueDispatchAttempt seededAttempt =
            await serviceDb.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId);
        long oldTimestamp = new DateTimeOffset(
            DateTime.SpecifyKind(
                seededAttempt.ClaimedAtUtc.AddHours(-1),
                DateTimeKind.Utc)).ToUnixTimeSeconds();
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath == "/server/history/job"
                ? JsonResponse(JsonSerializer.Serialize(new
                {
                    result = new
                    {
                        job_id = backendJobId,
                        filename = seededAttempt.BackendFileName,
                        status = "completed",
                        start_time = oldTimestamp,
                        end_time = oldTimestamp + 30,
                    },
                }))
                : throw new InvalidOperationException(
                    "A found authoritative detail must not fall back to the list."));
        using var http = new HttpClient(handler);
        var history = new MoonrakerClient(
            http,
            NullLogger<MoonrakerClient>.Instance,
            new BackendTimeoutSettings());
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);

        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        handler.RequestPaths.Should().Equal("/server/history/job");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_SameSecondProviderTimestamp_ResolvesCompleted()
    {
        const string backendJobId = "same-second-history";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        DateTime claimedAtUtc;
        await using (AppDbContext read = CreateContext())
        {
            claimedAtUtc = (await read.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId)).ClaimedAtUtc;
        }

        long providerTimestamp = new DateTimeOffset(
            DateTime.SpecifyKind(claimedAtUtc, DateTimeKind.Utc))
            .ToUnixTimeSeconds();
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = backendJobId,
                Filename = "same-second.gcode",
                Status = "completed",
                StartTime = providerTimestamp,
            }));

        await RunReconciliationAsync(printers.Object);

        await AssertReconciledTerminalAsync(
            fixture,
            attemptId,
            PrintJobStatus.Completed,
            DispatchClaimService.EventTypeJobCompleted,
            expectedFailureCode: null);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_MultiCopyBackendHistoryCompleted_RequeuesRemainingCopies()
    {
        // #1742: the CompletedOnBackend branch of the terminal-reconciliation switch
        // used to set job.Status = Completed unconditionally once backend history
        // proved the job finished, silently dropping any remaining copies for a
        // Copies > 1 job caught by periodic reconciliation instead of a live terminal
        // observation. Mirrors JobCompletion_MultiCopyRequeue_WritesNonMembershipEventAndSkipsHint
        // and OrphanSync_MultiCopyPrintingJob_RequeuesRemainingCopiesInsteadOfCompleting but
        // exercises the QueueReconciliationService history-driven producer path. Copies is
        // an immutable calibration provenance field once persisted, so the multi-copy shape
        // must be set at creation time (copies: 2).
        const string backendJobId = "multi-copy-history";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId, copies: 2);
        DateTime claimedAtUtc;
        await using (AppDbContext read = CreateContext())
        {
            claimedAtUtc = (await read.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId)).ClaimedAtUtc;
        }

        long providerTimestamp = new DateTimeOffset(
            DateTime.SpecifyKind(claimedAtUtc, DateTimeKind.Utc))
            .ToUnixTimeSeconds();
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = backendJobId,
                Filename = "multi-copy-history.gcode",
                Status = "completed",
                StartTime = providerTimestamp,
            }));

        await RunReconciliationAsync(printers.Object);

        // The helper's expectedStatus/expectedEventType assertions double as the
        // "must NOT write EventTypeJobCompleted for a non-terminal requeue" check
        // (see its `if (expectedStatus != PrintJobStatus.Completed)` branch).
        await AssertReconciledTerminalAsync(
            fixture,
            attemptId,
            PrintJobStatus.Queued,
            QueueLifecycleEventWriter.EventTypeJobCopyCompleted,
            expectedFailureCode: null);

        await using AppDbContext verify = CreateContext();
        PrintJob persistedJob = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        persistedJob.CompletedCopies.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_FilenameOnlyOneSecondBeforeClaimFloor_RetainsEveryFence()
    {
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId: null);
        DateTime claimedAtUtc;
        string backendFileName;
        await using (AppDbContext read = CreateContext())
        {
            QueueDispatchAttempt attempt =
                await read.QueueDispatchAttempts.SingleAsync(
                    candidate => candidate.Id == attemptId);
            claimedAtUtc = attempt.ClaimedAtUtc;
            backendFileName = attempt.BackendFileName ??
                throw new InvalidOperationException(
                    "The dispatch attempt must retain its backend filename.");
        }

        long providerTimestamp = new DateTimeOffset(
            DateTime.SpecifyKind(claimedAtUtc, DateTimeKind.Utc))
            .ToUnixTimeSeconds() - 1;
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryListAsync(
                fixture.PrinterId,
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryListProbeResult.Authoritative(
                new HistoryListResponse
                {
                    Jobs =
                    [
                        new HistoryJob
                        {
                            JobId = string.Empty,
                            Filename = backendFileName,
                            Status = "completed",
                            StartTime = providerTimestamp,
                        },
                    ],
                }));

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_ThirtySecondOldProviderTimestamp_RemainsIndeterminate()
    {
        const string backendJobId = "thirty-seconds-old-history";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId);
        DateTime claimedAtUtc;
        await using (AppDbContext read = CreateContext())
        {
            claimedAtUtc = (await read.QueueDispatchAttempts.SingleAsync(
                candidate => candidate.Id == attemptId)).ClaimedAtUtc;
        }

        long providerTimestamp = new DateTimeOffset(
            DateTime.SpecifyKind(
                claimedAtUtc.AddSeconds(-30),
                DateTimeKind.Utc))
            .ToUnixTimeSeconds();
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                fixture.PrinterId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = backendJobId,
                Filename = "old.gcode",
                Status = "completed",
                StartTime = providerTimestamp,
            }));

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_PrusaLinkMalformedMatchingIdentity_RetainsEveryFence()
    {
        const string backendJobId = "prusalink-missing-start";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.PrusaLink);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        using var handler = new HistoryAuthorityHandler(request =>
            request.RequestUri!.AbsolutePath.Contains(
                backendJobId,
                StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : JsonResponse(JsonSerializer.Serialize(new
                {
                    success = true,
                    count = 1,
                    results = new[]
                    {
                        new
                        {
                            id = backendJobId,
                            state = "completed",
                            job = new { file = new { name = "attempt.gcode" } },
                        },
                    },
                })));
        using var http = new HttpClient(handler);
        var history = new PrusaLinkClient(
            http,
            NullLogger<PrusaLinkClient>.Instance);
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history);

        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_SdcpMalformedMatchingIdentity_RetainsEveryFence()
    {
        const string backendJobId = "sdcp-missing-start";
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                backendJobId,
                PrinterBackend.SDCP);
        await using AppDbContext serviceDb = CreateContext();
        Printer printer = await serviceDb.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        var history = new Mock<ISupportsHistory>();
        history.Setup(client => client.GetHistoryJobAsync(
                It.IsAny<string>(),
                backendJobId,
                It.IsAny<PrinterCredential?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HistoryJobNotFoundException(backendJobId));
        history.Setup(client => client.GetHistoryListAsync(
                It.IsAny<string>(),
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<PrinterCredential?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse
            {
                Count = 1,
                Jobs = [],
                ExaminedSourceEntries = 1,
                ExcludedEntries =
                [
                    new HistoryExcludedEntryEvidence(
                        backendJobId,
                        Filename: null,
                        StartTime: null,
                        Reason: "malformed_history_detail"),
                ],
                AuthorityEvidence = new HistoryListAuthorityEvidence(
                    "sdcp",
                    SourceEntryCount: 1,
                    ExaminedEntryCount: 1,
                    StartsAtBeginning: true,
                    HasUnambiguousEnd: true,
                    CoversRequestedRange: true,
                    ExcludedEntryCount: 1),
            });
        PrintersService service = CreateConcreteHistoryPrintersService(
            serviceDb,
            printer,
            history.Object);

        await RunReconciliationAsync(service);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_FlashForgeUnsupportedHistory_RetainsEveryFence()
    {
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                "flashforge-history-id",
                PrinterBackend.FlashForge);
        await using (AppDbContext ageContext = CreateContext())
        {
            QueueDispatchOutbox command =
                await ageContext.QueueDispatchOutbox.SingleAsync(
                    candidate =>
                        candidate.EventType ==
                            BedClearAcknowledgementService.BackendStartCommandEventType &&
                        candidate.AttemptId == attemptId);
            command.CreatedAtUtc = DateTime.UtcNow.AddDays(-2);
            await ageContext.SaveChangesAsync();
        }

        Mock<IPrintersService> printers = CreateQuiescentHistoryProbe(
            fixture.PrinterId,
            "flashforge-history-id",
            HistoryListProbeResult.Unsupported());

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ReconcileStaleAttemptsAsync_LateEmptyHistory_RetainsClaimUntilExactEvidence()
    {
        const string backendId = "lost-response";
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(backendId);
        var clock = new ManualTimeProvider();
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow());
        var settings = new BackendTimeoutSettings { StatusPollTimeoutSeconds = 3 };
        DateTime deadline = (clock.GetUtcNow() + settings.StatusPollTimeout).UtcDateTime;
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(TimeSpan.FromSeconds(1)))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, IsOnline: true, State: "idle"));
        printers.Setup(p => p.ProbeHistoryJobAsync(fixture.PrinterId, backendId, It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(TimeSpan.FromSeconds(1)))
            .ReturnsAsync(HistoryJobProbeResult.NotFound());
        printers.Setup(p => p.ProbeHistoryListAsync(
                fixture.PrinterId, 100, null, It.IsAny<DateTime?>(), null, "desc", It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(TimeSpan.FromSeconds(1)))
            .ReturnsAsync(HistoryListProbeResult.Authoritative(new HistoryListResponse()));

        await RunReconciliationAsync(printers.Object, clock, settings);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        await using (AppDbContext verify = CreateContext())
        {
            QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync();
            attempt.ReconciliationCount.Should().Be(1);
            attempt.LastReconciledAtUtc.Should().Be(deadline);
            attempt.IsRetryable.Should().BeFalse();
            (await verify.PrintJobs.SingleAsync()).CompletedCopies.Should().Be(0);
            (await verify.QueueDispatchOutbox.CountAsync(e => e.AttemptId == attemptId &&
                e.EventType == DispatchClaimService.EventTypeReconciliationIndeterminate)).Should().Be(1);
        }

        printers.Setup(p => p.ProbeHistoryJobAsync(fixture.PrinterId, backendId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = backendId,
                Filename = "completed.gcode",
                Status = "completed",
                StartTime = clock.GetUtcNow().ToUnixTimeSeconds(),
            }));
        await RunReconciliationAsync(printers.Object, clock, settings);
        await RunReconciliationAsync(printers.Object, clock, settings);

        await AssertReconciledTerminalAsync(fixture, attemptId, PrintJobStatus.Completed,
            DispatchClaimService.EventTypeJobCompleted, expectedFailureCode: null);
        await using AppDbContext final = CreateContext();
        (await final.PrintJobs.SingleAsync()).CompletedCopies.Should().Be(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task ReconcileStaleAttemptsAsync_PrusaLinkDetailCancelled_OnlyPersistsLocalTimeout(bool shutdown)
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(
            "slow-detail", PrinterBackend.PrusaLink);
        var clock = new ManualTimeProvider();
        using var caller = new CancellationTokenSource();
        bool requestCancelled = false;
        using var handler = new AsyncMessageHandler((_, token) =>
        {
            if (shutdown)
            {
                caller.Cancel();
            }

            clock.Advance(DefaultBackendTimeoutValues.StatusPollTimeout);
            requestCancelled = token.IsCancellationRequested;
            token.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });
        using var http = new HttpClient(handler);
        await using AppDbContext db = CreateContext();
        PrintersService service = CreateConcreteHistoryPrintersService(
            db, await db.Printers.SingleAsync(), new PrusaLinkClient(http, NullLogger<PrusaLinkClient>.Instance));

        if (shutdown)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await RunReconciliationAsync(service, clock, ct: caller.Token));
        }
        else
        {
            await RunReconciliationAsync(service, clock, ct: caller.Token);
        }

        requestCancelled.Should().BeTrue();
        await AssertIndeterminateFencesAsync(fixture, attemptId);
        await using AppDbContext verify = CreateContext();
        (await verify.QueueDispatchAttempts.SingleAsync()).ReconciliationCount.Should().Be(shutdown ? 0 : 1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ReconcileStaleAttemptsAsync_FullBatchOfTimeouts_RotatesAcceptedAdHocLeases()
    {
        await using AppDbContext seed = CreateContext();
        await SeedCalibrationArtifactOnlyAsync(seed);
        Printer source = await seed.Printers.SingleAsync();
        for (int i = 0; i < 21; i++)
        {
            Printer printer = BuildPrinter(source.ManufacturerId, source.ModelId);
            seed.Printers.Add(printer);
            seed.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printer.Id });
            await seed.SaveChangesAsync();
            DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(printer.Id));
            DispatchClaimResult claim = await claims.AcquireAdHocClaimAsync(
                new AdHocDispatchClaimRequest(printer.Id, "op", "PrinterFile", "accepted.gcode"));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "accepted")).Should().BeTrue();
        }

        var clock = new ManualTimeProvider();
        clock.Advance(DateTimeOffset.UtcNow.AddMinutes(11) - clock.GetUtcNow());
        var printers = new Mock<IPrintersService>();
        printers.Setup(p => p.GetStatusDtoAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(DefaultBackendTimeoutValues.StatusPollTimeout))
            .ReturnsAsync((Guid id, CancellationToken _) => new PrinterStatusDto(id, IsOnline: false, State: "offline"));

        await RunReconciliationAsync(printers.Object, clock);

        await using AppDbContext first = CreateContext();
        (await first.QueueDispatchAttempts.CountAsync(a => a.Outcome == DispatchAttemptOutcome.Accepted))
            .Should().Be(21);
        (await first.PrinterDispatchStates.CountAsync(s => s.ActiveDispatchAttemptId != null)).Should().Be(21);
        Guid remaining = (await first.QueueDispatchAttempts.SingleAsync(a => a.LastReconciledAtUtc == null)).PrinterId;
        printers.Setup(p => p.GetStatusDtoAsync(remaining, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(remaining, IsOnline: true, State: "idle"));
        printers.Setup(p => p.ProbeHistoryJobAsync(remaining, "accepted", It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
            {
                JobId = "accepted",
                Filename = "accepted.gcode",
                Status = "completed",
                StartTime = clock.GetUtcNow().ToUnixTimeSeconds(),
            }));

        await RunReconciliationAsync(printers.Object, clock);

        await using AppDbContext verify = CreateContext();
        (await verify.QueueDispatchAttempts.SingleAsync(a => a.PrinterId == remaining))
            .BackendCallPhase.Should().Be(DispatchBackendCallPhase.Terminal);
        (await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == remaining))
            .ActiveDispatchAttemptId.Should().BeNull();
        (await verify.PrinterDispatchStates.CountAsync(s => s.ActiveDispatchAttemptId != null)).Should().Be(20);
    }

    [Theory]
    [InlineData("/api/printer", false)]
    [InlineData("/api/job", false)]
    [InlineData("/api/history/slow", false)]
    [InlineData("/api/printer", true)]
    [Trait("Category", "DbHeavy")]
    public async Task ReconcileStaleAttemptsAsync_OctoPrintReadCancelled_ContinuesOnlyAfterLocalTimeout(
        string stalledPath, bool shutdown)
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync("slow", PrinterBackend.OctoPrint);
        await using AppDbContext db = CreateContext();
        Printer slow = await db.Printers.SingleAsync();
        Printer healthy = BuildPrinter(slow.ManufacturerId, slow.ModelId);
        healthy.Backend = slow.Backend;
        db.Printers.Add(healthy);
        db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = healthy.Id });
        await db.SaveChangesAsync();
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(healthy.Id));
        DispatchClaimResult claim = await claims.AcquireAdHocClaimAsync(
            new AdHocDispatchClaimRequest(healthy.Id, "op", "PrinterFile", "healthy.gcode"));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        claim.Attempt!.BackendJobId = "healthy";
        await db.SaveChangesAsync();
        (await claims.RecordBackendCallStartedAsync(claim.Attempt.Id)).Should().BeTrue();
        (await claims.RecordUnknownOutcomeAsync(claim.Attempt.Id, "response lost")).Should().BeTrue();

        var clock = new ManualTimeProvider();
        clock.Advance(DateTimeOffset.UtcNow - clock.GetUtcNow());
        using var caller = new CancellationTokenSource();
        bool cancelled = false;
        var reads = new List<string>();
        using var handler = new AsyncMessageHandler((request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            bool isSlow = request.RequestUri.Host == slow.ServerUri!.Host;
            reads.Add($"{request.Method} {(isSlow ? "slow" : "healthy")} {path}");
            if (isSlow && !cancelled && path == stalledPath)
            {
                if (shutdown)
                {
                    caller.Cancel();
                }
                else
                {
                    clock.Advance(DefaultBackendTimeoutValues.StatusPollTimeout);
                }

                cancelled = token.IsCancellationRequested;
                token.ThrowIfCancellationRequested();
            }

            return Task.FromResult(JsonResponse(path switch
            {
                "/api/printer" => """{"state":{"text":"Operational","flags":{"operational":true}}}""",
                "/api/job" => "{}",
                _ => JsonSerializer.Serialize(new
                {
                    success = true,
                    name = isSlow ? "slow" : "healthy",
                    timestamp = clock.GetUtcNow().ToUnixTimeSeconds(),
                }),
            }));
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(http);
        var status = new OctoPrintStatusClient(client, new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance),
            new ManagedSpoolProviderHelper(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
                NullLogger<ManagedSpoolProviderHelper>.Instance), NullLogger<OctoPrintStatusClient>.Instance);
        PrintersService service = CreateConcreteHistoryPrintersService(db, slow, client, backendStatus: status);
        if (shutdown)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await RunReconciliationAsync(service, clock, ct: caller.Token));
        }
        else
        {
            await RunReconciliationAsync(service, clock, ct: caller.Token);
        }

        cancelled.Should().BeTrue();
        await AssertIndeterminateFencesAsync(fixture, attemptId);
        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt second = await verify.QueueDispatchAttempts.SingleAsync(a => a.PrinterId == healthy.Id);
        second.Outcome.Should().Be(shutdown ? DispatchAttemptOutcome.Unknown : DispatchAttemptOutcome.Accepted);
        if (!shutdown)
        {
            reads.IndexOf("GET healthy /api/printer").Should().BeGreaterThan(reads.IndexOf($"GET slow {stalledPath}"));
            second.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Terminal);
            (await verify.PrintJobs.SingleAsync()).CompletedCopies.Should().Be(0);
            await RunReconciliationAsync(service, clock);
            await AssertReconciledTerminalAsync(fixture, attemptId, PrintJobStatus.Completed,
                DispatchClaimService.EventTypeJobCompleted, expectedFailureCode: null);
        }

        reads.Should().OnlyContain(r => r.StartsWith("GET ", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/api/printer")]
    [InlineData("/api/job")]
    [Trait("Category", "DbHeavy")]
    public async Task ReconcileStaleAttemptsAsync_RepeatedOctoPrintDeadlines_KeepAcceptedLeaseAndBreakerHealthy(
        string stalledPath)
    {
        await using AppDbContext db = CreateContext();
        await SeedCalibrationArtifactOnlyAsync(db, PrinterBackend.OctoPrint);
        Printer printer = await db.Printers.SingleAsync();
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(printer.Id));
        DispatchClaimResult claim = await claims.AcquireAdHocClaimAsync(
            new AdHocDispatchClaimRequest(printer.Id, "op", "PrinterFile", "accepted.gcode"));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        (await claims.RecordBackendAcceptedAsync(attemptId, "accepted")).Should().BeTrue();

        var clock = new ManualTimeProvider();
        clock.Advance(DateTimeOffset.UtcNow.AddMinutes(11) - clock.GetUtcNow());
        var reads = new List<string>();
        int cancellations = 0;
        bool stall = true;
        using var handler = new AsyncMessageHandler(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            reads.Add($"{request.Method} {path}");
            if (stall && path == stalledPath)
            {
                Task pending = Task.Delay(Timeout.InfiniteTimeSpan, token);
                clock.Advance(DefaultBackendTimeoutValues.StatusPollTimeout);
                if (token.IsCancellationRequested)
                {
                    cancellations++;
                }

                await pending.WaitAsync(TimeSpan.FromSeconds(2));
            }

            return JsonResponse(path == "/api/printer"
                ? """{"state":{"text":"Operational","flags":{"operational":true}}}"""
                : """{"job":{"file":{"name":"accepted.gcode"}}}""");
        });
        using var http = new HttpClient(handler);
        var client = new OctoPrintClient(http);
        var breakers = new CircuitBreakerService(NullLogger<CircuitBreakerService>.Instance);
        CircuitBreaker breaker = breakers.GetCircuitBreaker($"octoprint-{printer.Id}");
        var status = new OctoPrintStatusClient(client, breakers,
            new ManagedSpoolProviderHelper(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
                NullLogger<ManagedSpoolProviderHelper>.Instance), NullLogger<OctoPrintStatusClient>.Instance);
        PrintersService service = CreateConcreteHistoryPrintersService(db, printer, client, backendStatus: status);

        // The sixth scan must reach HTTP even after five consecutive cancelled reads.
        using var assertions = new FluentAssertions.Execution.AssertionScope();
        string[] expectedReads = stalledPath == "/api/printer" ? ["GET /api/printer"] : ["GET /api/printer", "GET /api/job"];
        for (int scan = 1; scan <= 6; scan++)
        {
            reads.Clear();
            await RunReconciliationAsync(service, clock);

            reads.Should().Equal(expectedReads);
            cancellations.Should().Be(scan);
            breaker.State.Should().Be(CircuitState.Closed, "after scan {0}", scan);
            breaker.FailureCount.Should().Be(0, "after scan {0}", scan);
            await using AppDbContext verify = CreateContext();
            QueueDispatchAttempt attempt = await verify.QueueDispatchAttempts.SingleAsync();
            attempt.Id.Should().Be(attemptId);
            attempt.ReconciliationCount.Should().Be(scan);
            attempt.Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
            attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Accepted);
            attempt.RequiresReconciliation.Should().BeFalse();
            (await verify.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
        }

        stall = false;
        reads.Clear();
        PrinterStatusDto healthy = await status.GetPrinterStatusAsync(printer, CancellationToken.None);
        healthy.IsOnline.Should().BeTrue();
        healthy.JobName.Should().Be("accepted.gcode");
        reads.Should().Equal("GET /api/printer", "GET /api/job");
        breaker.State.Should().Be(CircuitState.Closed);
        breaker.FailureCount.Should().Be(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_NullHistoryProbe_RetainsEveryFence()
    {
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync("null-history-id");
        Mock<IPrintersService> printers = CreateQuiescentHistoryProbe(
            fixture.PrinterId,
            "null-history-id",
            historyProbe: null);

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Theory]
    [InlineData(HistoryProbeStatus.Unavailable)]
    [InlineData(HistoryProbeStatus.Error)]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_NonAuthoritativeHistoryProbe_RetainsEveryFence(
        HistoryProbeStatus status)
    {
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(
                $"history-{status.ToString().ToLowerInvariant()}");
        HistoryListProbeResult probe = status == HistoryProbeStatus.Unavailable
            ? HistoryListProbeResult.Unavailable()
            : HistoryListProbeResult.Error();
        Mock<IPrintersService> printers = CreateQuiescentHistoryProbe(
            fixture.PrinterId,
            $"history-{status.ToString().ToLowerInvariant()}",
            probe);

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_NoBackendJobId_AuthoritativeEmptyRetainsEveryFence()
    {
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync(backendJobId: null);
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryListAsync(
                fixture.PrinterId,
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryListProbeResult.Authoritative(
                new HistoryListResponse()));

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        printers.Verify(service => service.ProbeHistoryJobAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(service => service.ProbeHistoryListAsync(
            fixture.PrinterId,
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_UnknownOnlineState_RetainsEveryFenceWithoutHistoryProbe()
    {
        (Fixture fixture, Guid attemptId) =
            await SeedUnknownReconciliationAttemptAsync("unknown-state-id");
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                fixture.PrinterId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: true,
                State: "busy-but-unmapped"));

        await RunReconciliationAsync(printers.Object);

        await AssertIndeterminateFencesAsync(fixture, attemptId);
        printers.Verify(service => service.ProbeHistoryJobAsync(
            It.IsAny<Guid>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
        printers.Verify(service => service.ProbeHistoryListAsync(
            It.IsAny<Guid>(),
            It.IsAny<int?>(),
            It.IsAny<int?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<DateTime?>(),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_UnknownStartingAttempt_IgnoresCachedIdleState()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        DispatchClaimService claimService = CreateClaim(
            seed,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        await claimService.RecordUnknownOutcomeAsync(
            claim.Attempt!.Id,
            "response lost");

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(id => FreshPrinterSnapshot(id, "idle"), QueueActorIdentity.Scheduler);

        synced.Should().Be(0);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        job.Status.Should().Be(PrintJobStatus.Starting);
        state.ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_AcceptedPrintingJob_AuditsInvokingActor(bool previousAttemptStopped)
    {
        string actorSubject = Guid.NewGuid().ToString();
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        DispatchClaimService claimService = CreateClaim(
            seed,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        await claimService.RecordBackendAcceptedAsync(
            claim.Attempt!.Id,
            claim.Attempt.BackendFileName);

        seed.ChangeTracker.Clear();
        PrintJob printingJob = await seed.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        printingJob.ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        printingJob.UpdatedAt = printingJob.ActualStartTime.Value;
        await seed.SaveChangesAsync();

        PrinterStatusCacheSnapshot current = FreshPrinterSnapshot(fixture.PrinterId, "idle");
        if (previousAttemptStopped)
        {
            current = current with
            {
                Status = current.Status with
                {
                    UncommittedStopAttemptId = Guid.NewGuid(),
                    OfflineStopObservedAtUtc = claim.Attempt.ClaimedAtUtc.AddSeconds(-1),
                },
            };
        }

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(_ => current, actorSubject);

        synced.Should().Be(1);
        await using AppDbContext verify = CreateContext();
        PrintJob completedJob = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        completedJob.Status.Should().Be(PrintJobStatus.Completed);
        QueueOperationAudit audit = await verify.QueueOperationAudits.SingleAsync(
            candidate =>
                candidate.PrintJobId == fixture.JobId &&
                candidate.Operation == QueueAuditOperations.Reconciliation &&
                candidate.ReasonCode == "orphan_sync_completed");
        audit.ActorSubject.Should().Be(actorSubject);
        audit.Outcome.Should().Be(QueueAuditOutcomes.Success);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_MultiCopyPrintingJob_RequeuesRemainingCopiesInsteadOfCompleting()
    {
        // #1742: SyncOrphanedPrintingJobsAsync's completion-state branch used to set
        // job.Status = Completed unconditionally on a cached printer completion-state
        // observation, silently dropping any remaining copies for a Copies > 1 job. This
        // mirrors JobCompletion_MultiCopyRequeue_WritesNonMembershipEventAndSkipsHint but
        // exercises the orphan-sync producer path instead of the primary completion path.
        // Copies is an immutable calibration provenance field once persisted, so the
        // multi-copy shape must be set at creation time (copies: 2).
        string actorSubject = Guid.NewGuid().ToString();
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, copies: 2);
        DispatchClaimService claimService = CreateClaim(
            seed,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        await claimService.RecordBackendAcceptedAsync(
            claim.Attempt!.Id,
            claim.Attempt.BackendFileName);

        seed.ChangeTracker.Clear();
        PrintJob printingJob = await seed.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        printingJob.ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        printingJob.UpdatedAt = printingJob.ActualStartTime.Value;
        await seed.SaveChangesAsync();

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(id => FreshPrinterSnapshot(id, "idle"), actorSubject);

        synced.Should().Be(1);

        await using AppDbContext verify = CreateContext();
        PrintJob persistedJob = await verify.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        persistedJob.Status.Should().Be(
            PrintJobStatus.Queued,
            "one of two copies finished -- the job must requeue for the next copy, not exit the active set");
        persistedJob.CompletedCopies.Should().Be(1);

        QueueOperationAudit audit = await verify.QueueOperationAudits.SingleAsync(
            candidate =>
                candidate.PrintJobId == fixture.JobId &&
                candidate.Operation == QueueAuditOperations.Reconciliation &&
                candidate.ReasonCode == "orphan_sync_copy_completed");
        audit.ActorSubject.Should().Be(actorSubject);
        audit.Outcome.Should().Be(QueueAuditOutcomes.Success);

        // The REAL producer must write the non-membership-changing event type for this
        // in-set transition, not EventTypeJobCompleted or EventTypeJobOrphanSynced.
        QueueDispatchOutbox completionEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId)
            .OrderByDescending(e => e.Sequence)
            .FirstAsync();
        completionEvent.EventType.Should().Be(QueueLifecycleEventWriter.EventTypeJobCopyCompleted);
        completionEvent.EventType.Should().NotBe(QueueLifecycleEventWriter.EventTypeJobCompleted);
        completionEvent.EventType.Should().NotBe(DispatchClaimService.EventTypeJobOrphanSynced);
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("STOPPED", null, 1, true)]
    [InlineData("STOPPED", "READY", 1, true)]
    [InlineData("STOPPED", "IDLE", 1, true)]
    [InlineData("STOPPED", null, 2, true)]
    [InlineData("STOPPED", "READY", 2, true)]
    [InlineData("STOPPED", "BUSY,READY", 1, true)]
    [InlineData("Canceled", null, 1, false)]
    [InlineData("Canceled", "IDLE", 1, false)]
    public async Task OrphanSync_PrusaLinkStopWriteRolledBack_FailsJobInsteadOfCreditingCopy(
        string stopState,
        string? laterState,
        int copies,
        bool pollerAttemptsFailureWrite)
    {
        // #4140: PrusaLink STOPPED normalizes to Complete and later READY/IDLE to Idle. When
        // the poller's STOPPED failure write is lost, orphan recovery must not credit a copy.
        string actorSubject = Guid.NewGuid().ToString();
        (Fixture fixture, string backendFileName) =
            await SeedAcceptedPrusaLinkPrintAsync(copies, startedMinutesAgo: 10);
        var rollback = new RollbackSaveInterceptor();
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, rollback);

        await poller.TickAsync("PRINTING", backendFileName);
        await poller.TickAsync(stopState, backendFileName);
        if (laterState is not null)
        {
            foreach (string later in laterState.Split(','))
            {
                await poller.TickAsync(later, jobName: null);
            }
        }

        // The poller only writes a failure for states it classifies as failures; either way
        // the terminal outcome must not be persisted before orphan recovery runs.
        (rollback.Attempts > 0).Should().Be(
            pollerAttemptsFailureWrite,
            "the poller attempts a failure write only for states it classifies as failures");
        await using (AppDbContext beforeSync = CreateContext())
        {
            (await beforeSync.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId))
                .Status.Should().Be(PrintJobStatus.Printing);
        }

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(poller.Cache.GetSnapshot, actorSubject);

        synced.Should().Be(1);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Failed);
        job.CompletedCopies.Should().Be(0, "a stopped print is not a successful copy");
        job.FailureReason.Should().Contain(stopState);
        List<string?> reasonCodes = await verify.QueueOperationAudits
            .Where(candidate =>
                candidate.PrintJobId == fixture.JobId &&
                candidate.Operation == QueueAuditOperations.Reconciliation)
            .Select(candidate => candidate.ReasonCode)
            .ToListAsync();
        reasonCodes.Should().ContainSingle().Which.Should().Be("orphan_sync_failed");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkStopWriteCommitted_LeavesFailedJobUnchanged()
    {
        (Fixture fixture, string backendFileName) =
            await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, completionWriteInterceptor: null);

        await poller.TickAsync("PRINTING", backendFileName);
        await poller.TickAsync("STOPPED", backendFileName);
        await poller.TickAsync("READY", jobName: null);

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler);

        synced.Should().Be(0);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Failed);
        job.CompletedCopies.Should().Be(0);
        job.FailureReason.Should().Be("Printer state changed to STOPPED");
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrphanSync_PrusaLinkRetainedStop_DoesNotOverridePendingAbort(bool accepted)
    {
        (Fixture fixture, string file) = await SeedAcceptedPrusaLinkPrintAsync(copies: 2, startedMinutesAgo: 10);
        Guid id = fixture.PrinterId;
        await using var seed = CreateContext();
        var attempt = await seed.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.PrintJobId == fixture.JobId);
        await using var poller = new PrusaLinkPollerHarness(this, id, completionWriteInterceptor: null);
        await poller.TickAsync("PRINTING", file);

        async Task CheckFenceAsync()
        {
            poller.Cache.GetSnapshot(id)!.TerminalFailureState.Should().Be("STOPPED");
            await using var worker = CreateContext();
            (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
            var receipt = await worker.QueueDispatchOutbox.SingleAsync(e =>
                e.AttemptId == attempt.Id && e.EventType == BackendControlCommandConsumerService.ObservationEventType);
            BackendControlCommandConsumerService.ReadAbort(receipt.PayloadJson, attempt)!.CancellationObserved.Should().BeTrue();
            (await worker.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attempt.Id);
        }

        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                await poller.TickAsync("STOPPED", file);
                await poller.TickAsync("READY", null);
                await CheckFenceAsync();
                return accepted ? BackendControlOutcome.Accepted() : BackendControlOutcome.Unknown("Lost reply");
            });
        var controller = CreateJobQueueController(CreateManagementService(seed), Mock.Of<IBedClearAcknowledgementService>(), seed,
            controls: CreateOperatorControls(id, printers.Object, new ManualTimeProvider()));
        var response = await controller.AbortPrintAsync(fixture.JobId);
        response.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(accepted ? 200 : 503);
        printers.Verify(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        if (!accepted)
        {
            await CheckFenceAsync();
        }

        await using var verify = CreateContext();
        var job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(accepted ? PrintJobStatus.Queued : PrintJobStatus.Printing);
        job.CompletedCopies.Should().Be(0);
        (await verify.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(accepted ? null : attempt.Id);
        (await verify.QueueDispatchOutbox.CountAsync(e => e.AggregateId == fixture.JobId &&
            e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().Be(accepted ? 1 : 0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkStopWriteRolledBack_YoungJobIsLeftUntouched()
    {
        (Fixture fixture, string backendFileName) =
            await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 1);
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, new RollbackSaveInterceptor());

        await poller.TickAsync("PRINTING", backendFileName);
        await poller.TickAsync("STOPPED", backendFileName);

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler);

        synced.Should().Be(0);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Printing);
        job.CompletedCopies.Should().Be(0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkColdStartReady_StillCompletesWithoutStopEvidence()
    {
        (Fixture fixture, _) = await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, completionWriteInterceptor: null);

        await poller.TickAsync("READY", jobName: null);

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler);

        synced.Should().Be(1);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkStopBeforeClaim_DoesNotFailLaterSameNameFinish()
    {
        (Fixture fixture, string file) = await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, new RollbackSaveInterceptor());
        await poller.TickAsync("PRINTING", file);
        await poller.TickAsync("STOPPED", file);
        await poller.TickAsync("FINISHED", file);
        var snapshot = poller.Cache.GetSnapshot(fixture.PrinterId)!;
        snapshot.TerminalFailureState.Should().Be("STOPPED");

        // The linked printer clock predates both the prior stop and the immutable server claim.
        await using var worker = CreateContext();
        var attempt = await worker.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.PrintJobId == fixture.JobId);
        var previousStop = snapshot with { TerminalFailureObservedAtUtc = attempt.ClaimedAtUtc.AddSeconds(-1) };
        (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
            _ => previousStop, QueueActorIdentity.Scheduler)).Should().Be(1);
        await using var verify = CreateContext();
        var job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
        (await verify.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkDelayedStopPublication_DoesNotFailReplacement() =>
        CheckDelayedStopAsync(beforeCallback: false, retry: false);

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(false)]
    [InlineData(true)]
    public Task OrphanSync_PrusaLinkDelayedStopCallback_DoesNotConsumeReplacement(bool retry) =>
        CheckDelayedStopAsync(beforeCallback: true, retry);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkRenameAfterDelayedStop_AllowsLaterClaim() =>
        CheckDelayedStopAsync(beforeCallback: false, retry: false, rename: true);

    private async Task CheckDelayedStopAsync(bool beforeCallback, bool retry, bool rename = false)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        (await CreateCompletionService(seed).EnsureExternalPrintJobExistsAsync(id, "model.gcode")).Should().BeTrue();
        var completion = new Mock<IPrintJobCompletionService>();
        await using var poller = new PrusaTerminalPolls(seed, id, completion.Object);
        DispatchClaimResult? claim = null;
        int callbacks = 0;
        completion.Setup(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(), It.IsAny<PrinterTerminalObservation>(),
            It.IsAny<CancellationToken>())).Returns<Guid, string, PrinterTerminalObservation, CancellationToken>(
            async (_, reason, observed, token) =>
            {
                await using var db = CreateContext();
                if (++callbacks > 1)
                {
                    return await CreateCompletionService(db).MarkCurrentJobAsFailedAsync(id, reason, observed, token);
                }

                var terminal = beforeCallback ? new PrinterTerminalObservation("model.gcode") : observed;
                bool marked = await CreateCompletionService(db).MarkCurrentJobAsFailedAsync(id, reason, terminal, token);

                // Another host claims the same file after the failure commits but before publication.
                await using var peer = CreateContext();
                var claims = CreateClaim(peer, DispatchTestDoubles.OnlineIdleReader(id));
                claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
                    fixture.JobId, id, "operator-1", "Manual", null, null, null), token);
                if (claim.Attempt is { } replacement)
                {
                    await claims.RecordBackendAcceptedAsync(replacement.Id, "replacement", "model.gcode", token);
                }

                if (retry)
                {
                    throw new InvalidOperationException("Local terminal write interrupted");
                }

                if (!beforeCallback)
                {
                    return marked;
                }

                await using var local = CreateContext();
                return await CreateCompletionService(local).MarkCurrentJobAsFailedAsync(id, reason, observed, token);
            });

        await poller.TickAsync("PRINTING");
        await poller.TickAsync("STOPPED");
        var stop = poller.Cache.GetSnapshot(id)!;
        stop.TerminalFailureJobName.Should().Be("model.gcode");
        claim!.Success.Should().BeTrue(claim.ErrorDetail);
        seed.ChangeTracker.Clear();
        var attempt = await seed.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.PrintJobId == fixture.JobId);
        stop.Status.ObservationStartedAtUtc.Should().BeBefore(attempt.ClaimedAtUtc);
        stop.UpdatedAtUtc.Should().BeAfter(attempt.ClaimedAtUtc);
        (await seed.PrintJobs.SingleAsync(j => j.Id != fixture.JobId)).Status.Should().Be(PrintJobStatus.Failed);
        if (retry)
        {
            await poller.TickAsync("STOPPED");
        }

        callbacks.Should().Be(retry ? 2 : 1);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attempt.Id);
        (await seed.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        await seed.SaveChangesAsync();
        await using var early = CreateContext();
        (await CreateCompletionService(early).SyncOrphanedPrintingJobsAsync(
            poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
        if (rename)
        {
            (await seed.Printers.SingleAsync()).Name = "After replacement";
            await seed.SaveChangesAsync();
            poller.Invalidate();
        }

        await poller.TickAsync(rename ? "READY" : "FINISHED");
        await AssertOrphanFinishAsync(fixture, poller.Cache);
        stop.TerminalFailureObservedAtUtc.Should().Be(stop.Status.ObservationStartedAtUtc);
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("url")]
    [InlineData("port")]
    [InlineData("revision")]
    [InlineData("foreign-stop")]
    [InlineData("before-restored-poll")]
    public async Task OrphanSync_PrusaLinkDifferentSource_DoesNotInheritStop(string scenario)
    {
        (Fixture fixture, string file) = await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, completionWriteInterceptor: null);
        await using var db = CreateContext();
        Printer printer = await db.Printers.SingleAsync();
        string url = printer.ServerUrl;
        int port = printer.BackendPort;
        await poller.TickAsync("PRINTING", file);
        if (scenario == "port")
        {
            printer.BackendPort = port == 8888 ? 9999 : 8888;
        }
        else
        {
            printer.ServerUrl = "http://other.invalid";
        }

        await db.SaveChangesAsync();
        poller.Invalidate();
        if (scenario is "foreign-stop" or "before-restored-poll")
        {
            await poller.TickAsync("PRINTING", file);
        }

        if (scenario != "revision")
        {
            await poller.TickAsync("STOPPED", file);
        }

        printer.ServerUrl = url;
        printer.BackendPort = port;
        await db.SaveChangesAsync();
        poller.Invalidate();
        if (scenario == "revision")
        {
            await poller.TickAsync("STOPPED", file);
        }

        if (scenario is "before-restored-poll" or "revision")
        {
            await using var worker = CreateContext();
            (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
            (await worker.PrinterDispatchStates.SingleAsync()).ActiveJobId.Should().Be(fixture.JobId);
        }

        await poller.TickAsync("FINISHED", file);
        await AssertOrphanFinishAsync(fixture, poller.Cache);
        poller.Cache.GetSnapshot(fixture.PrinterId)!.TerminalFailureState.Should().BeNull();
    }

    [Theory]
    [InlineData("rename", "STOPPED")]
    [InlineData("notes", "STOPPED")]
    [InlineData("notes", "Canceled")]
    [InlineData("repoint", "STOPPED")]
    [InlineData("repoint-edit", "STOPPED")]
    [InlineData("before-stop", "STOPPED")]
    [InlineData("rename-before-stop", "STOPPED")]
    [InlineData("busy", "STOPPED")]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkEditedPrinter_DoesNotCreditLostStop(string edit, string stop)
    {
        (Fixture fixture, string file) = await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        Guid id = fixture.PrinterId;
        var rollback = new RollbackSaveInterceptor();
        await using var poller = new PrusaLinkPollerHarness(this, id, rollback);
        await using var db = CreateContext();
        var printer = await db.Printers.SingleAsync();
        var attempt = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.PrintJobId == fixture.JobId);
        string url = printer.ServerUrl;
        long revision = printer.Revision;
        await poller.TickAsync("PRINTING", file);
        bool beforeStop = edit is "before-stop" or "rename-before-stop";
        if (!beforeStop)
        {
            await poller.TickAsync(stop, file);
            poller.Cache.GetSnapshot(id)!.TerminalFailureState.Should().Be(stop);
            if (stop == "STOPPED")
            {
                rollback.Attempts.Should().BePositive();
            }
        }

        switch (edit)
        {
            case "rename":
            case "rename-before-stop":
                printer.Name = "Renamed printer";
                break;
            case "repoint":
            case "repoint-edit":
                printer.ServerUrl = "http://other.invalid";
                break;
            default:
                printer.Notes = "Updated notes";
                break;
        }

        await db.SaveChangesAsync();
        printer.Revision.Should().BeGreaterThan(revision);
        poller.Invalidate();
        if (edit is "repoint" or "repoint-edit")
        {
            if (edit == "repoint-edit")
            {
                await poller.TickAsync("PRINTING", file);
                printer.Notes = "Edited on the temporary endpoint";
                await db.SaveChangesAsync();
                poller.Invalidate();
            }

            await poller.TickAsync("READY", null);
            printer.ServerUrl = url;
            await db.SaveChangesAsync();
            poller.Invalidate();
        }
        else if (beforeStop)
        {
            await poller.TickAsync(stop, file);
        }
        else if (edit == "busy")
        {
            await poller.TickAsync("BUSY", file);
        }

        foreach (string state in new[] { "READY", "IDLE" })
        {
            await poller.TickAsync(state, null);
            await using var worker = CreateContext();
            (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
            (await worker.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attempt.Id);
            var job = await worker.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
            job.Status.Should().Be(PrintJobStatus.Printing);
            job.CompletedCopies.Should().Be(0);
            (await worker.QueueDispatchOutbox.AnyAsync(e => e.AggregateId == fixture.JobId &&
                (e.EventType == DispatchClaimService.EventTypeJobCompleted ||
                 e.EventType == DispatchClaimService.EventTypeJobOrphanSynced))).Should().BeFalse();
            (await worker.QueueOperationAudits.AnyAsync(a => a.Operation == QueueAuditOperations.Reconciliation)).Should().BeFalse();
        }

        await poller.TickAsync("FINISHED", file);
        await AssertOrphanFinishAsync(fixture, poller.Cache);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkEditedExternalPrinter_DoesNotCreditLostStop() =>
        CheckInterruptedExternalPrintAsync("notes");

    [Theory]
    [InlineData("repoint")]
    [InlineData("repoint-edit")]
    [InlineData("foreign-idle")]
    [InlineData("foreign-finish")]
    [InlineData("foreign-stop")]
    [InlineData("octo-idle")]
    [InlineData("octo-error")]
    [InlineData("octo-before-publication")]
    [InlineData("overlapping-activity")]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkRepointedExternalPrinter_DoesNotCreditForeignPrint(string scenario) =>
        CheckInterruptedExternalPrintAsync(scenario);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkRepointedExternalPrinter_AllowsLaterSameNamePrint() =>
        CheckLaterExternalPrintAsync(octo: false);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkRepointedExternalPrinter_AllowsLaterOctoPrint() =>
        CheckLaterExternalPrintAsync(octo: true);

    private async Task CheckLaterExternalPrintAsync(bool octo)
    {
        await using var db = CreateContext();
        Guid id = (await SeedCalibrationArtifactOnlyAsync(db, PrinterBackend.PrusaLink)).PrinterId;
        const string FileName = "external.gcode";
        var service = CreateCompletionService(db);
        (await service.EnsureExternalPrintJobExistsAsync(id, FileName)).Should().BeTrue();
        var original = await db.PrintJobs.SingleAsync(j => j.IsExternalPrint);
        original.ExternalJobId = "first-external-print";
        await db.SaveChangesAsync();
        await using var poller = new PrusaLinkPollerHarness(this, id, completionWriteInterceptor: null);
        await poller.TickAsync("PRINTING", FileName);
        await poller.TickAsync("STOPPED", FileName);
        await db.Entry(original).ReloadAsync();
        original.Status.Should().Be(PrintJobStatus.Failed);

        var printer = await db.Printers.SingleAsync();
        printer.ServerUrl = "http://other.invalid";
        if (octo)
        {
            printer.Backend = (int)PrinterBackend.OctoPrint;
        }

        await db.SaveChangesAsync();
        poller.Invalidate();
        (await service.EnsureExternalPrintJobExistsAsync(id, FileName)).Should().BeTrue();
        var replacement = await db.PrintJobs.SingleAsync(j => j.IsExternalPrint && j.Id != original.Id);
        replacement.ActualStartTime.Should().BeAfter(poller.Cache.GetSnapshot(id)!.TerminalFailureObservedAtUtc!.Value);
        if (octo)
        {
            await NotifyOctoPrintAsync(id, poller.Cache, FileName, "Operational");
        }
        else
        {
            await poller.TickAsync("PRINTING", FileName);
            await poller.TickAsync("FINISHED", FileName);
        }

        await db.Entry(replacement).ReloadAsync();
        replacement.Status.Should().Be(PrintJobStatus.Completed);
        replacement.CompletedCopies.Should().Be(1);
        (await db.QueueDispatchOutbox.Where(e => e.EventType == DispatchClaimService.EventTypeJobCompleted)
            .Select(e => e.AggregateId).SingleAsync()).Should().Be(replacement.Id);
    }

    private static IServiceCollection CompletionServices(PrinterStatusCache cache) =>
        new ServiceCollection()
            .AddSingleton<IPrinterStatusCacheReader>(cache)
            .AddSingleton<ILogger<PrintJobCompletionService>>(NullLogger<PrintJobCompletionService>.Instance)
            .AddSingleton(CreateHubContext())
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddScoped<IPrintJobCompletionService, PrintJobCompletionService>();

    private async Task NotifyOctoPrintAsync(
        Guid id, PrinterStatusCache cache, string file, string terminal, bool publishActive = true)
    {
        await using var services = CompletionServices(cache)
            .AddScoped(_ => CreateContext())
            .BuildServiceProvider();
        using var poller = new OctoPrintPollingService(CreateHubContext(),
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<OctoPrintPollingService>.Instance, cache);
        var callback = typeof(OctoPrintPollingService).GetMethod("CheckAndSyncJobCompletionAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (publishActive)
        {
            cache.UpdateStatus(new PrinterStatusDto(id, true, "Printing", JobName: file) { RawActivityState = "Printing" });
        }

        await (Task)callback.Invoke(poller, [id, "Printing", terminal, file, CancellationToken.None])!;
        cache.UpdateStatus(new PrinterStatusDto(id, true, terminal) { RawActivityState = terminal });
    }

    private async Task CheckInterruptedExternalPrintAsync(string scenario)
    {
        await using var db = CreateContext();
        Guid id = (await SeedCalibrationArtifactOnlyAsync(db, PrinterBackend.PrusaLink)).PrinterId;
        const string FileName = "external.gcode";
        (await CreateCompletionService(db).EnsureExternalPrintJobExistsAsync(id, FileName)).Should().BeTrue();
        var job = await db.PrintJobs.SingleAsync(j => j.IsExternalPrint);
        job.ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        await db.SaveChangesAsync();
        var rollback = new RollbackSaveInterceptor();
        await using var poller = new PrusaLinkPollerHarness(this, id, rollback);
        await poller.TickAsync("PRINTING", FileName);
        await poller.TickAsync("STOPPED", FileName);
        rollback.Attempts.Should().BePositive();
        rollback.Enabled = false;
        if (scenario == "overlapping-activity")
        {
            await poller.TickAsync("READY", null);
            await poller.TickAsync("BUSY", "other.gcode");
            poller.Cache.GetSnapshot(id)!.TerminalFailureJobName.Should().Be(FileName);
            poller.Cache.GetSnapshot(id)!.ActivePrintJobName.Should().Be("other.gcode");
        }

        var printer = await db.Printers.SingleAsync();
        string url = printer.ServerUrl;
        bool repoint = scenario != "notes";
        if (scenario.StartsWith("octo-", StringComparison.Ordinal))
        {
            printer.Backend = (int)PrinterBackend.OctoPrint;
        }

        if (repoint)
        {
            printer.ServerUrl = "http://other.invalid";
        }
        else
        {
            printer.Notes = "Edited after external stop";
        }

        await db.SaveChangesAsync();
        poller.Invalidate();
        if (scenario == "repoint-edit" || scenario.StartsWith("foreign-", StringComparison.Ordinal))
        {
            await poller.TickAsync("PRINTING", FileName);
        }

        if (scenario == "repoint-edit")
        {
            printer.Notes = "Edited while repointed";
            await db.SaveChangesAsync();
            poller.Invalidate();
        }

        async Task AssertStillPrintingAsync(string state)
        {
            if (printer.Backend == (int)PrinterBackend.OctoPrint)
            {
                await NotifyOctoPrintAsync(id, poller.Cache, FileName, scenario == "octo-error" ? "Error" : "Operational",
                    publishActive: scenario != "octo-before-publication");
            }
            else
            {
                await poller.TickAsync(state, state is "FINISHED" or "STOPPED" ? FileName : null);
            }

            await using var worker = CreateContext();
            await db.Entry(job).ReloadAsync();
            job.Status.Should().Be(PrintJobStatus.Printing, "the temporary printer's callback cannot settle the original job");
            (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
            await db.Entry(job).ReloadAsync();
            job.Status.Should().Be(PrintJobStatus.Printing);
            job.ActiveExternalPrinterId.Should().Be(id);
            job.CompletedCopies.Should().Be(0);
            (await db.QueueDispatchAttempts.AnyAsync()).Should().BeFalse();
            (await db.QueueDispatchOutbox.AnyAsync(e => e.AggregateId == job.Id &&
                (e.EventType == DispatchClaimService.EventTypeJobCompleted ||
                 e.EventType == DispatchClaimService.EventTypeJobOrphanSynced))).Should().BeFalse();
        }

        await AssertStillPrintingAsync(scenario switch
        {
            "foreign-finish" => "FINISHED",
            "foreign-stop" => "STOPPED",
            _ => "READY",
        });
        if (repoint)
        {
            printer.ServerUrl = url;
            printer.Backend = (int)PrinterBackend.PrusaLink;
            await db.SaveChangesAsync();
            poller.Invalidate();
            await AssertStillPrintingAsync("IDLE");
        }

        await poller.TickAsync("FINISHED", FileName);
        await using var finish = CreateContext();
        (await CreateCompletionService(finish).SyncOrphanedPrintingJobsAsync(
            poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(1);
        await db.Entry(job).ReloadAsync();
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
        (await db.QueueDispatchOutbox.CountAsync(e => e.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
    }

    [Theory]
    [InlineData(false, "first.gcode")]
    [InlineData(false, "second.gcode")]
    [InlineData(true, "first.gcode")]
    [InlineData(true, "second.gcode")]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkLaterBusyStop_SurvivesEditWithEarlierGuard(bool leased, string file) =>
        CheckLaterBusyStopAsync(leased, file, editBeforeStop: false);

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    [InlineData(false, "Operational", false)]
    [InlineData(false, "Operational", true)]
    [InlineData(false, "Error", false)]
    [InlineData(false, "Error", true)]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkLaterBusyStop_EditBeforeStopPreservesBothObservations(
        bool leased, string? octoTerminal, bool publishActive) =>
        CheckLaterBusyStopAsync(leased, "second.gcode", editBeforeStop: true, octoTerminal, publishActive);

    private async Task CheckLaterBusyStopAsync(
        bool leased, string file, bool editBeforeStop, string? octoTerminal = null, bool publishActive = false)
    {
        await using var db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        var printer = await db.Printers.SingleAsync();
        string url = printer.ServerUrl;
        var service = CreateCompletionService(db);
        (await service.EnsureExternalPrintJobExistsAsync(id, "first.gcode")).Should().BeTrue();
        var original = await db.PrintJobs.SingleAsync(j => j.IsExternalPrint);
        original.ExternalJobId = "earlier-occurrence";
        await db.SaveChangesAsync();
        await using var poller = new PrusaLinkPollerHarness(this, id, completionWriteInterceptor: null);
        await poller.TickAsync("PRINTING", "first.gcode");
        await poller.TickAsync("STOPPED", "first.gcode");
        await db.Entry(original).ReloadAsync();
        original.Status.Should().Be(PrintJobStatus.Failed);

        async Task EditAsync(string endpoint, string notes, string state)
        {
            printer.ServerUrl = endpoint;
            printer.Notes = notes;
            await db.SaveChangesAsync();
            poller.Invalidate();
            await poller.TickAsync(state, state == "PRINTING" ? "other.gcode" : null);
        }

        if (editBeforeStop)
        {
            await poller.TickAsync("READY", null);
        }
        else
        {
            if (leased)
            {
                await EditAsync("http://other.invalid", "B active", "PRINTING");
                await EditAsync("http://other.invalid", "B edited", "READY");
            }

            await EditAsync(url, "A edited", "READY");
        }

        Guid? attemptId = null;
        PrintJob current;
        if (leased)
        {
            await using var owner = CreateContext();
            var claims = CreateClaim(owner, DispatchTestDoubles.OnlineIdleReader(id));
            var claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, id, "operator-1", "Manual", null, null, null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            (await claims.RecordBackendAcceptedAsync(attemptId.Value, "second", file)).Should().BeTrue();
            current = await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
            await db.Entry(current).ReloadAsync();
            current.ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
            await db.SaveChangesAsync();
        }
        else
        {
            (await service.EnsureExternalPrintJobExistsAsync(id, file)).Should().BeTrue();
            current = await db.PrintJobs.SingleAsync(j => j.IsExternalPrint && j.Id != original.Id);
        }

        await poller.TickAsync("BUSY", file);
        if (editBeforeStop)
        {
            var snapshot = poller.Cache.GetSnapshot(id)!;
            snapshot.TerminalFailureJobName.Should().Be("first.gcode");
            snapshot.ActivePrintObserved.Should().BeTrue();
            snapshot.ActivePrintJobName.Should().Be(file);
        }
        else
        {
            await poller.TickAsync("STOPPED", file);
            poller.Cache.GetSnapshot(id)!.TerminalFailureJobName.Should().Be(file);
        }

        if (leased)
        {
            if (editBeforeStop)
            {
                await EditAsync(url, "before second stop", "STOPPED");
                await poller.TickAsync("READY", null);
            }
            else
            {
                await EditAsync(url, "after second stop", "READY");
            }

            await using var worker = CreateContext();
            (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
            (await worker.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
        }
        else if (octoTerminal is not null)
        {
            printer.Backend = (int)PrinterBackend.OctoPrint;
            await db.SaveChangesAsync();
            poller.Invalidate();
            await NotifyOctoPrintAsync(id, poller.Cache, file, octoTerminal, publishActive);
        }
        else
        {
            await EditAsync("http://other.invalid", "repoint", "READY");
            await poller.TickAsync("PRINTING", file);
            await poller.TickAsync("FINISHED", file);
        }

        await db.Entry(current).ReloadAsync();
        current.Status.Should().Be(PrintJobStatus.Printing);
        current.CompletedCopies.Should().Be(0);
        (await db.QueueDispatchOutbox.AnyAsync(e => e.AggregateId == current.Id &&
            (e.EventType == DispatchClaimService.EventTypeJobCompleted ||
             e.EventType == DispatchClaimService.EventTypeJobOrphanSynced))).Should().BeFalse();
        if (leased)
        {
            await poller.TickAsync("FINISHED", file);
            await AssertOrphanFinishAsync(fixture, poller.Cache);
        }
        else
        {
            current.ActiveExternalPrinterId.Should().Be(id);
            printer.Backend = (int)PrinterBackend.PrusaLink;
            await EditAsync(url, "restored", "READY");
            await poller.TickAsync("PRINTING", file);
            await poller.TickAsync("FINISHED", file);
            await db.Entry(current).ReloadAsync();
            current.Status.Should().Be(PrintJobStatus.Completed);
            current.CompletedCopies.Should().Be(1);
            (await db.QueueDispatchOutbox.CountAsync(e => e.AggregateId == current.Id &&
                e.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkPollOwnedMetadata_PreservesLostFailure(bool saveDuringStop)
    {
        await using var seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        var claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(id));
        var claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid", "model.gcode")).Should().BeTrue();
        seed.ChangeTracker.Clear();
        (await seed.PrintJobs.SingleAsync()).ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        await seed.SaveChangesAsync();
        var rollback = new RollbackSaveInterceptor();
        await using var db = CreateContext(rollback);
        await using var poller = new PrusaTerminalPolls(seed, id, CreateCompletionService(db));
        await poller.TickAsync("PRINTING");
        if (saveDuringStop)
        {
            poller.EnableInfoUpdate();
        }

        await poller.TickAsync("STOPPED");
        if (!saveDuringStop)
        {
            poller.EnableInfoUpdate();
        }

        await poller.TickAsync("READY");
        rollback.Attempts.Should().BePositive();
        (await seed.Printers.AsNoTracking().SingleAsync()).HasMmu.Should().BeTrue();
        await using var worker = CreateContext();
        (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
            poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(1);
        var job = await seed.PrintJobs.AsNoTracking().SingleAsync();
        job.Status.Should().Be(PrintJobStatus.Failed);
        job.FailureReason.Should().Contain("STOPPED");
        job.CompletedCopies.Should().Be(0);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
    }

    private async Task AssertOrphanFinishAsync(Fixture fixture, PrinterStatusCache cache)
    {
        await using var worker = CreateContext();
        (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
            cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(1);
        await using var verify = CreateContext();
        var job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
        job.FailureReason.Should().BeNull();
        (await verify.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await verify.QueueDispatchOutbox.Where(e => e.AggregateId == fixture.JobId &&
            (e.EventType == DispatchClaimService.EventTypeJobCompleted ||
             e.EventType == DispatchClaimService.EventTypeJobOrphanSynced))
            .Select(e => e.EventType).ToListAsync()).Should().ContainSingle().Which.Should().Be(DispatchClaimService.EventTypeJobCompleted);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkStopOfDifferentPrint_StillCreditsJob() =>
        CheckDifferentPrintAsync(edit: false);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OrphanSync_PrusaLinkEditedPrinter_DifferentPrintStillCreditsJob() =>
        CheckDifferentPrintAsync(edit: true);

    private async Task CheckDifferentPrintAsync(bool edit)
    {
        (Fixture fixture, _) = await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, new RollbackSaveInterceptor());

        await poller.TickAsync("PRINTING", "unrelated-print.gcode");
        await poller.TickAsync("STOPPED", "unrelated-print.gcode");
        if (edit)
        {
            await using var db = CreateContext();
            (await db.Printers.SingleAsync()).Notes = "After unrelated stop";
            await db.SaveChangesAsync();
            poller.Invalidate();
        }

        await poller.TickAsync("READY", jobName: null);

        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler);

        synced.Should().Be(1);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Completed, "a stop of another print is not evidence about this job");
        job.CompletedCopies.Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OrphanSync_PrusaLinkLaterPrintClearsStopEvidence_CreditsFinishedJob()
    {
        (Fixture fixture, string backendFileName) =
            await SeedAcceptedPrusaLinkPrintAsync(copies: 1, startedMinutesAgo: 10);
        var rollback = new RollbackSaveInterceptor();
        await using var poller = new PrusaLinkPollerHarness(this, fixture.PrinterId, rollback);

        // An unnamed stop cannot be attributed by identity, so only clearing on the next
        // active print keeps it from failing the job that then finishes.
        await poller.TickAsync("PRINTING", jobName: null);
        await poller.TickAsync("STOPPED", jobName: null);
        await poller.TickAsync("READY", jobName: null);
        await poller.TickAsync("PRINTING", backendFileName);
        await poller.TickAsync("FINISHED", backendFileName);

        rollback.Attempts.Should().BeGreaterThan(0, "the poller's completion write must be lost");
        await using AppDbContext syncContext = CreateContext();
        int synced = await CreateCompletionService(syncContext)
            .SyncOrphanedPrintingJobsAsync(poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler);

        synced.Should().Be(1);
        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
    }

    private async Task<(Fixture Fixture, string BackendFileName)> SeedAcceptedPrusaLinkPrintAsync(
        int copies,
        int startedMinutesAgo)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(
            seed,
            withAck: true,
            backend: PrinterBackend.PrusaLink,
            copies: copies);
        DispatchClaimService claimService = CreateClaim(
            seed,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        await claimService.RecordBackendAcceptedAsync(
            claim.Attempt!.Id,
            claim.Attempt.BackendFileName);

        seed.ChangeTracker.Clear();
        PrintJob printingJob = await seed.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        printingJob.ActualStartTime = DateTime.UtcNow.AddMinutes(-startedMinutesAgo);
        printingJob.UpdatedAt = printingJob.ActualStartTime.Value;
        await seed.SaveChangesAsync();
        return (fixture, claim.Attempt.BackendFileName!);
    }

    /// <summary>
    /// Drives the real <see cref="PrusaLinkPollingService"/> one poll tick at a time against a
    /// fake PrusaLink client, a real <see cref="PrinterStatusCache"/>, and a real completion
    /// service resolved from a fresh DI scope per terminal write.
    /// </summary>
    private sealed class PrusaLinkPollerHarness : IAsyncDisposable
    {
        private static readonly MethodInfo PollPrinterAsync = typeof(PrusaLinkPollingService)
            .GetMethod("PollPrinterAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        private readonly Guid _printerId;
        private readonly Mock<IPrusaLinkClient> _client = new(MockBehavior.Loose);
        private readonly ServiceProvider _services;
        private readonly PrusaLinkPollingService _poller;

        public PrusaLinkPollerHarness(
            QueueProductionCallChainTests owner,
            Guid printerId,
            IInterceptor? completionWriteInterceptor)
        {
            _printerId = printerId;
            Cache = new PrinterStatusCache(
                NullLogger<PrinterStatusCache>.Instance,
                new Mock<IDiagnosticChannelService>(MockBehavior.Loose).Object);
            var printers = new Mock<IPrintersRepository>();
            printers.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(printerId, It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await using var db = owner.CreateContext();
                    return await db.Printers.AsNoTracking().SingleAsync(p => p.Id == printerId);
                });
            _services = CompletionServices(Cache)
                .AddSingleton(_client.Object)
                .AddSingleton(Mock.Of<IUnitOfWork>(u => u.Printers == printers.Object))
                .AddSingleton(new ManagedSpoolProviderHelper(
                    new Mock<ISpoolmanStatusCache>(MockBehavior.Loose).Object,
                    NullLogger<ManagedSpoolProviderHelper>.Instance))
                .AddScoped(_ => completionWriteInterceptor is null
                    ? owner.CreateContext()
                    : owner.CreateContext(completionWriteInterceptor))
                .BuildServiceProvider();

            var clients = new Mock<IHubClients>();
            clients.Setup(c => c.Group(It.IsAny<string>())).Returns(new Mock<IClientProxy>().Object);
            var hub = new Mock<IHubContext<PrinterHub>>();
            hub.Setup(h => h.Clients).Returns(clients.Object);
            _poller = new PrusaLinkPollingService(
                hub.Object,
                _services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PrusaLinkPollingService>.Instance,
                Cache);
        }

        public PrinterStatusCache Cache { get; }

        public void Invalidate() => typeof(PrusaLinkPollingService)
            .GetMethod("OnPrinterInvalidated", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(_poller, [_printerId]);

        public async Task TickAsync(string state, string? jobName)
        {
            PrinterStatusCacheSnapshot? before = Cache.GetSnapshot(_printerId);
            _client
                .Setup(c => c.GetCompositeStatusAsync(
                    It.IsAny<string>(),
                    It.IsAny<PrinterCredential?>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PrusaCompositeStatus(
                    IsOnline: true,
                    State: state,
                    Progress: null,
                    JobName: jobName,
                    ThumbnailUrl: null,
                    CameraStreamUrl: null,
                    CameraSnapshotUrl: null));

            // The tick writes the cache after its terminal sync, then waits for the next poll;
            // cancel only once the cache has moved so the terminal write runs uncancelled.
            using CancellationTokenSource cts = new();
            var loop = (Task)PollPrinterAsync.Invoke(_poller, [_printerId, cts.Token])!;
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            while (ReferenceEquals(Cache.GetSnapshot(_printerId), before) &&
                   !loop.IsCompleted &&
                   DateTime.UtcNow < deadline)
            {
                await Task.Delay(10);
            }

            await cts.CancelAsync();
            try
            {
                await loop;
            }
            catch (OperationCanceledException)
            {
                // Expected: the loop exits at its inter-poll delay.
            }

            PrinterStatusCacheSnapshot? after = Cache.GetSnapshot(_printerId);
            after.Should().NotBeNull("the tick must publish an observation");
            after.Should().NotBeSameAs(before, "the tick must publish a new observation");
            after!.Status.RawActivityState.Should().Be(state);
        }

        public async ValueTask DisposeAsync()
        {
            _poller.Dispose();
            await _services.DisposeAsync();
        }
    }

    private sealed class RollbackSaveInterceptor : SaveChangesInterceptor
    {
        private int _attempts;

        public int Attempts => Volatile.Read(ref _attempts);

        public bool Enabled { get; set; } = true;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!Enabled)
            {
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }

            Interlocked.Increment(ref _attempts);
            throw new InvalidOperationException("Simulated rollback of the poller's terminal write.");
        }
    }

    // =========================================================================
    // Terminal cleanup
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalCleanup_RemovingQueuedJob_InvalidatesItsAcknowledgement()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        bool removed = await CreateQueueService(ctx).RemoveJobAsync(fixture.JobId, null, CancellationToken.None);
        removed.Should().BeTrue();

        await using AppDbContext verify = CreateContext();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        state.AcknowledgedJobId.Should().BeNull("removing the acknowledged job must invalidate its acknowledgement");
        state.AcknowledgementIdempotencyKey.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AckInvalidationDrift_UrgentInsertionInvalidatesAcknowledgement()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        GcodeFile source = await ctx.GcodeFiles.SingleAsync(file => file.Id == fixture.GcodeId);
        var standardArtifact = new GcodeFile
        {
            Id = Guid.NewGuid(),
            FolderId = source.FolderId,
            Name = "urgent-standard.gcode",
            FileName = "urgent-standard.gcode",
            FilePath = "/gcode",
            FileSizeBytes = 100,
            FileHash = new string('1', 64),
            ContentSha256 = new string('1', 64),
        };
        ctx.GcodeFiles.Add(standardArtifact);
        await ctx.SaveChangesAsync();

        _ = await CreateQueueService(ctx).AddJobToQueueAsync(
            new QueuePrintJobDto
            {
                GcodeFileId = standardArtifact.Id,
                AssignedPrinterId = fixture.PrinterId,
                Priority = PrintJobPriority.Urgent,
                Copies = 1,
            },
            CalibrationOwnerId,
            CancellationToken.None);

        await using AppDbContext verify = CreateContext();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        state.AcknowledgedJobId.Should().BeNull("a reorder invalidates the bed-clear acknowledgement");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task EtagMutation_PriorityUpdateWithStaleIfMatch_IsRejected()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);

        await using AppDbContext ctx = CreateContext();

        Func<Task> act = async () => await CreateQueueService(ctx).UpdateJobPriorityAsync(
            fixture.JobId,
            new UpdateJobPriorityDto
            {
                Priority = PrintJobPriority.Urgent,
                IfMatchJobRowVersion = Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<QueueRevisionConflictException>();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task EtagMutation_GenericUpdateCannotSetStartingOrPrinting()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);

        await using AppDbContext ctx = CreateContext();
        PrintJob job = await ctx.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);

        Func<Task> act = async () => await CreateQueueService(ctx).UpdateJobAsync(
            fixture.JobId,
            new UpdatePrintJobStatusDto
            {
                IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
                Status = PrintJobStatus.Printing,
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<System.ComponentModel.DataAnnotations.ValidationException>()
            .WithMessage("*cannot be set through the generic update endpoint*");
    }

    // =========================================================================
    // Immutability
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Immutability_FlippingCalibrationToStandardInTheSameSaveIsRejected()
    {
        await using AppDbContext seed = CreateContext();
        // This test asserts an immutability guard keyed on the job actually starting as
        // FilamentCalibration, so it must keep that job kind unlike other fixtures here.
        Fixture fixture = await SeedCalibrationAsync(
            seed, withAck: false, jobKind: JobKind.FilamentCalibration);

        await using AppDbContext ctx = CreateContext();
        PrintJob job = await ctx.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);

        // The classic bypass: disarm the guard by changing the kind in the same save.
        job.JobKind = JobKind.Standard;
        job.CalibrationAttemptId = Guid.NewGuid();

        Func<Task> act = async () => await ctx.SaveChangesAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*immutable*");
    }

    // =========================================================================
    // Durable event envelope: isolation, gaps, de-duplication, redaction
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Events_EnvelopeIdentityIsStableAcrossRedeliveries()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        _ = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox row = await verify.QueueDispatchOutbox.SingleAsync(e =>
            e.AggregateId == fixture.JobId &&
            e.EventType == "PrintFarmer.Queue.JobDispatchStarted.v1");
        Guid? calibrationAttemptId = await verify.PrintJobs
            .Where(job => job.Id == fixture.JobId)
            .Select(job => job.CalibrationAttemptId)
            .SingleAsync();

        QueueEventEnvelope first = QueueEventEnvelope.FromOutbox(
            row.Id, row.Sequence, row.CreatedAtUtc, row.EventType,
            jobId: row.AggregateId, printerId: row.PrinterId,
            calibrationAttemptId: row.CalibrationAttemptId,
            jobRevision: row.AggregateRowVersion, dispatchStateRevision: row.DispatchStateRowVersion,
            attemptId: row.AttemptId, attemptNumber: row.AttemptNumber,
            attemptOutcome: row.AttemptOutcome, bedClearState: row.BedClearState,
            bedClearCommandId: row.BedClearCommandId,
            bedClearExpiresAtUtc: row.BedClearExpiresAtUtc,
            failureRetryable: row.FailureRetryable,
            failureRequiresReconciliation: row.FailureRequiresReconciliation,
            payloadJson: row.PayloadJson,
            jobLogicalRevision: row.JobRevision,
            dispatchStateLogicalRevision: row.DispatchStateRevision,
            schemaVersion: row.SchemaVersion);

        QueueEventEnvelope redelivery = QueueEventEnvelope.FromOutbox(
            row.Id, row.Sequence, row.CreatedAtUtc, row.EventType,
            jobId: row.AggregateId, printerId: row.PrinterId,
            calibrationAttemptId: row.CalibrationAttemptId,
            jobRevision: row.AggregateRowVersion, dispatchStateRevision: row.DispatchStateRowVersion,
            attemptId: row.AttemptId, attemptNumber: row.AttemptNumber,
            attemptOutcome: row.AttemptOutcome, bedClearState: row.BedClearState,
            bedClearCommandId: row.BedClearCommandId,
            bedClearExpiresAtUtc: row.BedClearExpiresAtUtc,
            failureRetryable: row.FailureRetryable,
            failureRequiresReconciliation: row.FailureRequiresReconciliation,
            payloadJson: row.PayloadJson,
            jobLogicalRevision: row.JobRevision,
            dispatchStateLogicalRevision: row.DispatchStateRevision,
            schemaVersion: row.SchemaVersion);

        redelivery.Should().Be(first, "a redelivery must be byte-identical so consumers can de-duplicate");
        first.EventId.Should().Be(row.Id, "the envelope id is the durable outbox row id");
        first.OccurredAtUtc.Should().Be(row.CreatedAtUtc, "the envelope time is the durable write time");
        first.Sequence.Should().BeGreaterThan(0, "the sequence enables gap detection");
        first.AttemptId.Should().Be(row.AttemptId);
        first.AttemptNumber.Should().Be(row.AttemptNumber);
        first.AttemptOutcome.Should().Be(row.AttemptOutcome);
        row.SchemaVersion.Should().Be(QueueEventSchemaVersions.Current);
        first.SchemaVersion.Should().Be(row.SchemaVersion);
        first.CalibrationAttemptId.Should().Be(calibrationAttemptId);
        first.BedClearState.Should().Be("Consumed");
        first.BedClearCommandId.Should().NotBeNull();
        first.JobLogicalRevision.Should().BeGreaterThan(0);
        first.DispatchStateLogicalRevision.Should().BeGreaterThan(0);

        QueueEventEnvelope printerHint = first.RedactForPrinter();
        printerHint.EventType.Should().Be("PrintFarmer.Queue.PrinterStateChanged.v1");
        printerHint.PrinterId.Should().Be(first.PrinterId);
        printerHint.JobId.Should().BeNull();
        printerHint.ProjectId.Should().BeNull();
        printerHint.CalibrationAttemptId.Should().BeNull();
        printerHint.AttemptId.Should().BeNull();
        printerHint.AttemptNumber.Should().BeNull();
        printerHint.AttemptOutcome.Should().BeNull();
        printerHint.BedClearCommandId.Should().BeNull();
        printerHint.JobRevision.Should().BeNull();
        printerHint.DispatchStateRevision.Should().BeNull();
        printerHint.PayloadJson.Should().BeNull();

        QueueEventEnvelope legacy = QueueEventEnvelope.FromOutbox(
            Guid.NewGuid(),
            row.Sequence + 1,
            row.CreatedAtUtc,
            "PrintFarmer.Queue.Legacy.v1",
            schemaVersion: "1");
        legacy.SchemaVersion.Should().Be("1");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Events_LogicalRevisionsAreServerDerivedAndMatchCommittedAggregates()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext beforeContext = CreateContext();
        long priorRevision = await beforeContext.PrintJobs
            .Where(job => job.Id == fixture.JobId)
            .Select(job => job.Revision)
            .SingleAsync();

        await using AppDbContext claimContext = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                claimContext,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "op",
                "Manual",
                fixture.AckKey,
                null,
                null));
        result.Success.Should().BeTrue(result.ErrorDetail);

        await using AppDbContext verify = CreateContext();
        PrintJob job = await verify.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState dispatchState = await verify.PrinterDispatchStates
            .SingleAsync(state => state.PrinterId == fixture.PrinterId);
        QueueDispatchOutbox queueEvent = await verify.QueueDispatchOutbox
            .SingleAsync(evt =>
                evt.AggregateId == fixture.JobId &&
                evt.EventType == "PrintFarmer.Queue.JobDispatchStarted.v1");

        job.Revision.Should().Be(priorRevision + 1);
        queueEvent.JobRevision.Should().Be(job.Revision);
        queueEvent.DispatchStateRevision.Should().Be(dispatchState.Revision);

        job.Revision = 999_999;
        job.Name = "caller-cannot-author-revision";
        await verify.SaveChangesAsync();
        job.Revision.Should().Be(priorRevision + 2);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Events_PayloadIsRedacted_NoCredentialsUrlsOrPaths()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        _ = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox row = await verify.QueueDispatchOutbox.SingleAsync(e =>
            e.AggregateId == fixture.JobId &&
            e.EventType == "PrintFarmer.Queue.JobDispatchStarted.v1");

        row.PayloadJson.Should().NotContain("http", "payloads must never carry private URLs");
        row.PayloadJson.Should().NotContain("apiKey", "payloads must never carry credentials");
        row.PayloadJson.Should().NotContain("/gcode", "payloads must never carry filesystem paths");

        using JsonDocument doc = JsonDocument.Parse(row.PayloadJson);
        doc.RootElement.TryGetProperty("jobId", out _).Should().BeTrue("payloads carry public identifiers");

        QueueOperationAudit audit = await verify.QueueOperationAudits
            .FirstAsync(a => a.PrintJobId == fixture.JobId && a.Operation == QueueAuditOperations.DispatchClaim);
        audit.DetailJson.Should().NotBeNull();
        audit.DetailJson!.Should().NotContain("http", "audit detail must never carry private URLs");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ResourceAuthorization_RequiresSourceAndDestinationGroupAccess()
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        Guid actorId = Guid.NewGuid();
        var sourceGroup = new PrinterGroup
        {
            Id = Guid.NewGuid(),
            Name = $"source-{Guid.NewGuid():N}",
        };
        var destinationGroup = new PrinterGroup
        {
            Id = Guid.NewGuid(),
            Name = $"destination-{Guid.NewGuid():N}",
        };
        var restrictedRole = new Role
        {
            Id = Guid.NewGuid(),
            Name = $"restricted-{Guid.NewGuid():N}",
            DisplayName = "Restricted source role",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        context.PrinterGroups.AddRange(sourceGroup, destinationGroup);
        context.Roles.Add(restrictedRole);
        context.PrinterGroupAccesses.Add(new PrinterGroupAccess
        {
            Id = Guid.NewGuid(),
            PrinterGroupId = sourceGroup.Id,
            RoleId = restrictedRole.Id,
            AccessLevel = PrinterGroupAccessLevel.Submit,
        });

        Printer printer = await context.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        printer.PrinterGroupId = destinationGroup.Id;
        var gcode = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "restricted-source.gcode",
            FileName = "restricted-source.gcode",
            FilePath = "/gcode",
            FileHash = new string('d', 64),
            FileSizeBytes = 1,
            PrinterGroupId = sourceGroup.Id,
        };
        context.GcodeFiles.Add(gcode);
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = gcode.Name,
            GcodeFileId = gcode.Id,
            AssignedPrinterId = printer.Id,
            CreatorSubject = actorId.ToString(),
            JobKind = JobKind.Standard,
            Status = PrintJobStatus.Completed,
            Priority = (int)PrintJobPriority.Normal,
            QueuePosition = 1,
            Copies = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        context.PrintJobs.Add(job);
        await context.SaveChangesAsync();

        var authorization = new QueueResourceAuthorizationService(context);
        bool allowed = await authorization.CanActorAccessJobAsync(
            actorId.ToString(),
            job.Id,
            PrinterGroupAccessLevel.Submit);

        allowed.Should().BeFalse(
            "destination access cannot launder a job whose source G-code group is restricted");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Events_SequencesAreUniqueAndGapFreeAcrossProducers()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        _ = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));

        await using AppDbContext verify = CreateContext();
        List<long> sequences = await verify.QueueDispatchOutbox
            .OrderBy(e => e.Sequence)
            .Select(e => e.Sequence)
            .ToListAsync();

        sequences.Should().OnlyHaveUniqueItems("the unique index fences duplicate sequences");
        sequences.Should().BeInAscendingOrder();
        sequences.First().Should().Be(1, "the counter is seeded at 0 and the first allocation is 1");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OutboxPublisher_CrashAfterLease_RecoversGenericEventForRedelivery()
    {
        var clock = new ManualTimeProvider();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        await using (AppDbContext seed = CreateContext())
        {
            await seed.Database.MigrateAsync();
            await using var transaction = await seed.Database.BeginTransactionAsync();
            seed.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = Guid.NewGuid(),
                EventType = QueueLifecycleEventWriter.EventTypeJobCompleted,
                SchemaVersion = "1",
                PayloadJson = "{}",
                Status = QueueOutboxEventStatus.Processing,
                AttemptCount = 1,
                LastAttemptedAtUtc = now.AddHours(-1),
                CreatedAtUtc = now.AddHours(-1),
            });
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .BuildServiceProvider();
        await using (provider)
        {
            var publisher = new QueueOutboxPublisherService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                Mock.Of<IHubContext<PrinterHub>>(),
                NullLogger<QueueOutboxPublisherService>.Instance,
                timeProvider: clock);

            await publisher.RecoverStaleLeasesAsync(CancellationToken.None);
        }

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox recovered = await verify.QueueDispatchOutbox.SingleAsync();
        recovered.Status.Should().Be(QueueOutboxEventStatus.Pending);
        recovered.RetryAfterUtc.Should().Be(now);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task CancelJobAsync_FakeClock_PersistsLocalAndControlIntentAuditTimestamps(bool active)
    {
        var clock = new ManualTimeProvider();
        await using AppDbContext db = CreateContext();
        Fixture fixture;
        if (active)
        {
            (fixture, _) = await SeedUnknownReconciliationAttemptAsync("cancel-clock");
        }
        else
        {
            fixture = await SeedCalibrationAsync(db, withAck: false);
        }

        PrintJob job = await db.PrintJobs.SingleAsync(value => value.Id == fixture.JobId);
        await CreateManagementService(db, timeProvider: clock).CancelJobAsync(
            fixture.JobId.ToString(), "operator-1", Convert.ToBase64String(job.RowVersion!));

        db.ChangeTracker.Clear();
        QueueOperationAudit audit = await db.QueueOperationAudits.SingleAsync(
            value => value.PrintJobId == fixture.JobId && value.Operation == QueueAuditOperations.JobCancel);
        audit.OccurredAtUtc.Should().Be(clock.GetUtcNow().UtcDateTime);
        audit.Outcome.Should().Be(QueueAuditOutcomes.Success);
        if (active)
        {
            QueueDispatchOutbox command = await db.QueueDispatchOutbox.SingleAsync(
                value => value.AggregateId == fixture.JobId && value.EventType == BackendControlCommandConsumerService.EventType);
            command.CreatedAtUtc.Should().Be(clock.GetUtcNow().UtcDateTime);
        }
    }

    [Theory]
    [InlineData("active", PrintJobStatus.Printing)]
    [InlineData("completed", PrintJobStatus.Completed)]
    [InlineData("failed", PrintJobStatus.Failed)]
    [InlineData("cancelled", PrintJobStatus.Cancelled)]
    [InlineData("absent", PrintJobStatus.Assigned)]
    [InlineData("unknown", PrintJobStatus.Starting)]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_FakeClock_PersistsTransitionAndHelperTimestamps(
        string outcome, PrintJobStatus expectedStatus)
    {
        const string backendId = "clock-reconciliation";
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync(backendId);
        var clock = new ManualTimeProvider();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        DateTime claimedAt = now.AddMinutes(-11);
        Guid startCommandId;
        Guid controlCommandId = Guid.NewGuid();
        await using (AppDbContext seed = CreateContext())
        {
            await using var transaction = await seed.Database.BeginTransactionAsync();
            QueueDispatchAttempt attempt = await seed.QueueDispatchAttempts.SingleAsync(value => value.Id == attemptId);
            attempt.ClaimedAtUtc = claimedAt;
            attempt.BackendFileName = "clock.gcode";
            BedClearCommandRecord bedClear = await seed.BedClearCommandRecords.SingleAsync(
                value => value.DispatchAttemptId == attemptId);
            startCommandId = bedClear.OutboxEventId;
            bedClear.UpdatedAtUtc = claimedAt;
            QueueDispatchOutbox startCommand = await seed.QueueDispatchOutbox.SingleAsync(
                value => value.Id == startCommandId);
            startCommand.Status = QueueOutboxEventStatus.Processing;
            startCommand.AttemptId = attemptId;
            if (outcome is "completed" or "failed" or "cancelled")
            {
                seed.QueueDispatchOutbox.Add(new QueueDispatchOutbox
                {
                    Id = controlCommandId,
                    Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                    AggregateType = nameof(PrintJob),
                    AggregateId = fixture.JobId,
                    PrinterId = fixture.PrinterId,
                    AttemptId = attemptId,
                    EventType = BackendControlCommandConsumerService.EventType,
                    PayloadJson = "{\"operation\":\"cancel\"}",
                    Status = QueueOutboxEventStatus.Pending,
                    CreatedAtUtc = claimedAt,
                });
            }

            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        Mock<IPrintersService> printers = CreateQuiescentHistoryProbe(
            fixture.PrinterId, backendId,
            HistoryListProbeResult.Authoritative(new HistoryListResponse()));
        printers.Setup(value => value.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                fixture.PrinterId,
                IsOnline: outcome != "unknown",
                State: outcome == "active" ? "printing" : "idle",
                FileName: "clock.gcode")
            {
                ObservationStartedAtUtc = now,
                ActiveJobElapsedSeconds = outcome == "active" ? TimeSpan.FromMinutes(5).TotalSeconds : null,
            });
        if (outcome is "completed" or "failed" or "cancelled")
        {
            printers.Setup(value => value.ProbeHistoryJobAsync(
                    fixture.PrinterId, backendId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(HistoryJobProbeResult.Found(new HistoryJob
                {
                    JobId = backendId,
                    Filename = "clock.gcode",
                    Status = outcome,
                    StartTime = new DateTimeOffset(claimedAt).ToUnixTimeSeconds(),
                }));
        }

        await RunReconciliationAsync(printers.Object, clock);

        await using AppDbContext verify = CreateContext();
        QueueDispatchAttempt reconciled = await verify.QueueDispatchAttempts.SingleAsync(value => value.Id == attemptId);
        reconciled.LastReconciledAtUtc.Should().Be(now);
        reconciled.UpdatedAtUtc.Should().Be(now);
        PrintJob job = await verify.PrintJobs.SingleAsync(value => value.Id == fixture.JobId);
        job.Status.Should().Be(expectedStatus);
        QueueOperationAudit audit = await verify.QueueOperationAudits.SingleAsync(
            value => value.DispatchAttemptId == attemptId && value.Operation == QueueAuditOperations.Reconciliation);
        audit.OccurredAtUtc.Should().Be(now);
        QueueDispatchOutbox evt = await verify.QueueDispatchOutbox.OrderByDescending(value => value.Sequence).FirstAsync();
        evt.CreatedAtUtc.Should().Be(now);
        if (outcome != "unknown")
        {
            job.UpdatedAt.Should().Be(now);
            JobStateHistory history = await verify.JobStateHistories
                .Where(value => value.JobId == fixture.JobId)
                .OrderByDescending(value => value.TransitionedAtUtc == now)
                .FirstAsync();
            history.TransitionedAtUtc.Should().Be(now);
            history.CreatedAt.Should().Be(now);
            (await verify.BedClearCommandRecords.SingleAsync(value => value.OutboxEventId == startCommandId))
                .UpdatedAtUtc.Should().Be(now);
            (await verify.QueueDispatchOutbox.SingleAsync(value => value.Id == startCommandId))
                .CompletedAtUtc.Should().Be(now);
        }

        if (outcome is "active" or "completed" or "failed" or "cancelled")
        {
            reconciled.BackendAcceptedAtUtc.Should().Be(now);
        }

        if (outcome is "completed" or "failed" or "cancelled" or "absent")
        {
            reconciled.TerminalAtUtc.Should().Be(now);
        }

        if (outcome is "completed" or "failed" or "cancelled")
        {
            job.ActualEndTime.Should().Be(now);
            (await verify.QueueDispatchOutbox.SingleAsync(value => value.Id == controlCommandId))
                .CompletedAtUtc.Should().Be(now);
        }
    }

    [Theory]
    [InlineData("idle", "cancel")]
    [InlineData("finished", "abort")]
    [InlineData("printing", "cancel")]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_UnsettledStart_ExposesRecoveryWithoutReplayingHardware(
        string reconnectedState, string operation)
    {
        Fixture fixture;
        Guid attemptId;
        var clock = new ManualTimeProvider();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
            DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
            DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            attemptId = claim.Attempt!.Id;
            (await claims.RecordBackendCallStartedAsync(attemptId)).Should().BeTrue();
            claim.Attempt.ClaimedAtUtc = now.AddHours(-22);
            claim.Attempt.BackendCallStartedAtUtc = now.AddMinutes(-10);
            await seed.SaveChangesAsync();
        }

        var printers = new Mock<IPrintersService>();
        printers.SetupSequence(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, false, null))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, true, reconnectedState, FileName: "unrelated.bgcode"));
        await RunReconciliationAsync(printers.Object, clock);
        await using (AppDbContext fresh = CreateContext())
        {
            (await fresh.QueueDispatchAttempts.FindAsync(attemptId))!.Outcome.Should().Be(DispatchAttemptOutcome.InProgress,
                "the deadline is measured from backend I/O, not claim acquisition");
        }

        clock.Advance(TimeSpan.FromTicks(1));
        await using (AppDbContext beforeScan = CreateContext())
        {
            PrintJob reviewed = await beforeScan.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
            await SeedLegacyControlAsync(CreateManagementService(beforeScan), reviewed, operation == "abort");
        }

        await RunReconciliationAsync(printers.Object, clock);
        clock.Advance(TimeSpan.FromMinutes(2));
        await RunReconciliationAsync(printers.Object, clock);
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.SingleAsync(a => a.Id == attemptId);
        attempt.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
        attempt.RequiresReconciliation.Should().BeTrue();
        attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.AwaitingReconciliation);
        attempt.BackendSenderSettledAtUtc.Should().BeNull();
        attempt.BackendAcceptedAtUtc.Should().BeNull();
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        state.ActiveDispatchAttemptId.Should().Be(attemptId);
        state.PhysicalControlCommandId.Should().Be(attemptId);
        state.PhysicalControlRequiresReconciliation.Should().BeTrue();
        PrintJob job = await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Starting);
        BackendControlOperation control = operation == "abort" ? BackendControlOperation.Abort : BackendControlOperation.Cancel;
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, control, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Rejected("unsupported", "Backend does not support this operation."));
        JobQueueController afterScan = CreateJobQueueController(CreateManagementService(db),
            Mock.Of<IBedClearAcknowledgementService>(), db, controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        IActionResult refusal = operation == "abort"
            ? await afterScan.AbortPrintAsync(fixture.JobId)
            : await afterScan.CancelJobAsync(fixture.JobId);
        refusal.Should().BeAssignableTo<ObjectResult>().Subject.StatusCode.Should().Be(502);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, control, It.IsAny<CancellationToken>()), Times.Once);
        (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == BackendControlCommandConsumerService.EventType))
            .Should().Be(1, "the fresh action must not enqueue another command");
        printers.Verify(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Exactly(2));

        var recovery = new DispatchRecoveryService(db, new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()), clock, NullLogger<DispatchRecoveryService>.Instance);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = attemptId,
            ClaimRevision = attempt.Revision,
            PhysicalCheckConfirmed = true,
        };
        DispatchRecoveryResult denied = await recovery.RecoverAsync(fixture.PrinterId, "operator-1", state.Revision,
            RevisionETag.EncodeQuoted(state.Revision), "not-isolated", request, null, CancellationToken.None);
        denied.StatusCode.Should().Be(409);
        denied.BodyJson.Should().Contain("rejected_sender_isolation_required");
        request.SenderIsolationConfirmed = true;
        DispatchRecoveryResult recovered = await recovery.RecoverAsync(fixture.PrinterId, "operator-1", state.Revision,
            RevisionETag.EncodeQuoted(state.Revision), "confirmed-isolated", request, null, CancellationToken.None);
        recovered.StatusCode.Should().Be(200, recovered.BodyJson);
        await using AppDbContext verify = CreateContext();
        PrinterDispatchState released = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        released.ActiveDispatchAttemptId.Should().BeNull();
        released.PhysicalControlCommandId.Should().BeNull();
        released.AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        released.BedPreConfirmed.Should().BeFalse();
        (await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).BlockedReasonCode.Should().Be(JobBlockedReasonCode.OperatorRecoveryRequired);
        (await verify.QueueDispatchOutbox.SingleAsync(c => c.EventType == BackendControlCommandConsumerService.EventType))
            .Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task Reconciler_FakeClock_UsesStrictStaleBoundary()
    {
        (Fixture fixture, Guid attemptId) = await SeedUnknownReconciliationAttemptAsync("boundary");
        var clock = new ManualTimeProvider();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        await using (AppDbContext seed = CreateContext())
        {
            QueueDispatchAttempt attempt = await seed.QueueDispatchAttempts.SingleAsync(value => value.Id == attemptId);
            attempt.Outcome = DispatchAttemptOutcome.InProgress;
            attempt.RequiresReconciliation = false;
            attempt.ClaimedAtUtc = now.AddMinutes(-10);
            await seed.SaveChangesAsync();
        }

        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(value => value.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, IsOnline: false, State: null));
        await RunReconciliationAsync(printers.Object, clock);
        printers.Verify(value => value.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Never);
        clock.Advance(TimeSpan.FromTicks(1));
        await RunReconciliationAsync(printers.Object, clock);
        printers.Verify(value => value.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Once);
        await using AppDbContext verify = CreateContext();
        (await verify.QueueDispatchAttempts.SingleAsync(value => value.Id == attemptId))
            .UpdatedAtUtc.Should().Be(now.AddTicks(1));
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OutboxPublisher_FakeClock_PreservesLeaseAndDueBoundariesAndCommandExclusions()
    {
        var clock = new ManualTimeProvider();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        var rows = new List<QueueDispatchOutbox>();
        await using (AppDbContext seed = CreateContext())
        {
            await seed.Database.MigrateAsync();
            await using var transaction = await seed.Database.BeginTransactionAsync();
            foreach ((string type, QueueOutboxEventStatus status, DateTime? retry) in new[]
            {
                ("clock-event", QueueOutboxEventStatus.Processing, (DateTime?)null),
                ("clock-event", QueueOutboxEventStatus.Pending, (DateTime?)now),
                ("clock-event", QueueOutboxEventStatus.Pending, (DateTime?)now.AddTicks(1)),
                (BedClearAcknowledgementService.BackendStartCommandEventType, QueueOutboxEventStatus.Processing, (DateTime?)null),
                (BackendControlCommandConsumerService.EventType, QueueOutboxEventStatus.Processing, (DateTime?)null),
                (BedClearAcknowledgementService.BackendStartCommandEventType, QueueOutboxEventStatus.Pending, (DateTime?)now),
                (BackendControlCommandConsumerService.EventType, QueueOutboxEventStatus.Pending, (DateTime?)now),
            })
            {
                var row = new QueueDispatchOutbox
                {
                    Id = Guid.NewGuid(),
                    Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                    AggregateType = nameof(PrintJob),
                    AggregateId = Guid.NewGuid(),
                    EventType = type,
                    Status = status,
                    PayloadJson = "{}",
                    LastAttemptedAtUtc = type == "clock-event" ? now.AddMinutes(-10) : now.AddHours(-1),
                    RetryAfterUtc = retry,
                    CreatedAtUtc = now.AddHours(-1),
                };
                rows.Add(row);
                seed.QueueDispatchOutbox.Add(row);
            }

            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString, sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .BuildServiceProvider();
        using var publisher = new QueueOutboxPublisherService(
            provider.GetRequiredService<IServiceScopeFactory>(), CreateHubContext(),
            NullLogger<QueueOutboxPublisherService>.Instance, timeProvider: clock);
        await publisher.RecoverStaleLeasesAsync(CancellationToken.None);
        await publisher.ProcessPendingEventsAsync(CancellationToken.None);
        await using (AppDbContext verify = CreateContext())
        {
            List<QueueDispatchOutbox> persisted = await verify.QueueDispatchOutbox.OrderBy(value => value.Sequence).ToListAsync();
            persisted[0].Status.Should().Be(QueueOutboxEventStatus.Processing);
            persisted[1].Status.Should().Be(QueueOutboxEventStatus.Published);
            persisted[1].LastAttemptedAtUtc.Should().Be(now);
            persisted[1].CompletedAtUtc.Should().Be(now);
            persisted[2].Status.Should().Be(QueueOutboxEventStatus.Pending);
            persisted.Skip(3).Select(value => value.Status).Should().Equal(rows.Skip(3).Select(value => value.Status));
        }

        clock.Advance(TimeSpan.FromTicks(1));
        await publisher.RecoverStaleLeasesAsync(CancellationToken.None);
        await using AppDbContext recovered = CreateContext();
        QueueDispatchOutbox stale = await recovered.QueueDispatchOutbox.SingleAsync(value => value.Id == rows[0].Id);
        stale.Status.Should().Be(QueueOutboxEventStatus.Pending);
        stale.RetryAfterUtc.Should().Be(now.AddTicks(1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(10)]
    public async Task OutboxPublisher_FakeClock_RetryAndDeadLetterUseSendCompletionTime(int attemptCount)
    {
        var clock = new ManualTimeProvider();
        DateTime now = clock.GetUtcNow().UtcDateTime;
        var proxy = new Mock<IClientProxy>();
        proxy.Setup(value => value.SendCoreAsync(It.IsAny<string>(), It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                clock.Advance(TimeSpan.FromSeconds(2));
                return Task.FromException(new InvalidOperationException("delivery failed"));
            });
        var clients = new Mock<IHubClients>();
        clients.Setup(value => value.Group(It.IsAny<string>())).Returns(proxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);
        using var publisher = new QueueOutboxPublisherService(
            Mock.Of<IServiceScopeFactory>(), hub.Object,
            NullLogger<QueueOutboxPublisherService>.Instance, timeProvider: clock);
        var row = new QueueDispatchOutbox
        {
            Id = Guid.NewGuid(),
            AggregateId = Guid.NewGuid(),
            AggregateType = nameof(PrintJob),
            EventType = "clock-event",
            PayloadJson = "{}",
            Status = QueueOutboxEventStatus.Processing,
            CreatedAtUtc = now.AddDays(-1),
            AttemptCount = attemptCount,
        };

        await publisher.ProcessSingleEventAsync(row, CancellationToken.None);

        row.LastError.Should().Be("delivery failed");
        row.CreatedAtUtc.Should().Be(now.AddDays(-1));
        if (attemptCount == 10)
        {
            row.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
            row.CompletedAtUtc.Should().Be(now.AddSeconds(2));
        }
        else
        {
            row.Status.Should().Be(QueueOutboxEventStatus.Pending);
            row.RetryAfterUtc.Should().Be(now.AddSeconds(2 + 10 * Math.Pow(2, attemptCount - 1)));
            row.CompletedAtUtc.Should().BeNull();
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OutboxPublisher_SkipsDiscoveryHintAndSendsPersistedEnvelope()
    {
        var clock = new ManualTimeProvider();
        DateTime occurredAt = clock.GetUtcNow().UtcDateTime.AddDays(-1);
        Guid calibrationAttemptId = Guid.NewGuid();
        QueueDispatchOutbox row;
        await using (AppDbContext seed = CreateContext())
        {
            await seed.Database.MigrateAsync();
            await using var transaction = await seed.Database.BeginTransactionAsync();
            row = new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = Guid.NewGuid(),
                CalibrationAttemptId = calibrationAttemptId,
                EventType = "PrintFarmer.Queue.ResourceDiscoveryProbe.v1",
                SchemaVersion = QueueEventSchemaVersions.Current,
                PayloadJson = "{}",
                Status = QueueOutboxEventStatus.Processing,
                CreatedAtUtc = occurredAt,
            };
            seed.QueueDispatchOutbox.Add(row);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var proxy = new Mock<IClientProxy>();
        proxy
            .Setup(client => client.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Callback(() => clock.Advance(TimeSpan.FromSeconds(3)))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients
            .Setup(client => client.Group(It.IsAny<string>()))
            .Returns(proxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(context => context.Clients).Returns(clients.Object);
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .BuildServiceProvider();
        await using (provider)
        {
            var publisher = new QueueOutboxPublisherService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                hub.Object,
                NullLogger<QueueOutboxPublisherService>.Instance,
                timeProvider: clock);

            await publisher.ProcessSingleEventAsync(row, CancellationToken.None);
        }

        row.CompletedAtUtc.Should().Be(clock.GetUtcNow().UtcDateTime);
        row.Status.Should().Be(QueueOutboxEventStatus.Published);
        proxy.Verify(client => client.SendCoreAsync(
            "queueevent",
            It.Is<object?[]>(arguments =>
                ((QueueEventEnvelope)arguments[0]!).OccurredAtUtc == occurredAt &&
                ((QueueEventEnvelope)arguments[0]!).EventId == row.Id &&
                ((QueueEventEnvelope)arguments[0]!).Sequence == row.Sequence),
            It.IsAny<CancellationToken>()), Times.Once);

        // #1731: the outbox publisher no longer broadcasts "queueresourceschanged" for
        // ordinary job/dispatch/bed-clear lifecycle events -- that hint is now sent only
        // by IQueueSubscriptionMembershipNotifier, invoked directly from the actual
        // membership-changing mutation points (see
        // PrinterGroupServiceMembershipNotificationTests for that coverage).
        proxy.Verify(client => client.SendCoreAsync(
            "queueresourceschanged",
            It.IsAny<object?[]>(),
            It.IsAny<CancellationToken>()), Times.Never);
        proxy.Verify(client => client.SendCoreAsync(
            "queueevent",
            It.Is<object?[]>(arguments =>
                IsExpectedQueueEnvelope(arguments, calibrationAttemptId)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("PrintFarmer.Queue.JobQueued.v1")]
    [InlineData("PrintFarmer.Queue.CalibrationJobQueued.v1")]
    [InlineData("PrintFarmer.Queue.JobCompleted.v1")]
    [InlineData("PrintFarmer.Queue.JobFailed.v1")]
    [InlineData("PrintFarmer.Queue.JobCancelled.v1")]
    [InlineData("PrintFarmer.Queue.JobOrphanSynced.v1")]
    public async Task OutboxPublisher_SendsDiscoveryHintForMembershipChangingJobTransitions(
        string membershipChangingEventType)
    {
        // #1731 PR #1741 review (Bishop): GetSubscriptionResourcesAsync's active jobIds/
        // projectIds snapshot changes on these transitions even with no authorization
        // change -- the outbox publisher must still narrowly re-fire the discovery hint
        // for exactly this set, not just skip it unconditionally as before.
        QueueDispatchOutbox row;
        await using (AppDbContext seed = CreateContext())
        {
            await seed.Database.MigrateAsync();
            await using var transaction = await seed.Database.BeginTransactionAsync();
            row = new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = Guid.NewGuid(),
                EventType = membershipChangingEventType,
                SchemaVersion = QueueEventSchemaVersions.Current,
                PayloadJson = "{}",
                Status = QueueOutboxEventStatus.Processing,
                CreatedAtUtc = DateTime.UtcNow,
            };
            seed.QueueDispatchOutbox.Add(row);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var proxy = new Mock<IClientProxy>();
        proxy
            .Setup(client => client.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients
            .Setup(client => client.Group(It.IsAny<string>()))
            .Returns(proxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(context => context.Clients).Returns(clients.Object);
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .BuildServiceProvider();
        await using (provider)
        {
            var membershipNotifier = new QueueSubscriptionMembershipNotifier(
                hub.Object,
                NullLogger<QueueSubscriptionMembershipNotifier>.Instance);
            var publisher = new QueueOutboxPublisherService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                hub.Object,
                NullLogger<QueueOutboxPublisherService>.Instance,
                membershipNotifier);

            await publisher.ProcessSingleEventAsync(row, CancellationToken.None);
        }

        proxy.Verify(client => client.SendCoreAsync(
            "queueresourceschanged",
            It.IsAny<object?[]>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OutboxPublisher_SkipsDiscoveryHintForJobAbortedEvent()
    {
        // "abort" returns the job to PrintJobStatus.Queued (still active), so unlike
        // JobCancelled/JobCompleted/JobFailed it must NOT re-trigger the discovery hint.
        QueueDispatchOutbox row;
        await using (AppDbContext seed = CreateContext())
        {
            await seed.Database.MigrateAsync();
            await using var transaction = await seed.Database.BeginTransactionAsync();
            row = new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                AggregateType = nameof(PrintJob),
                AggregateId = Guid.NewGuid(),
                EventType = QueueLifecycleEventWriter.EventTypeJobAborted,
                SchemaVersion = QueueEventSchemaVersions.Current,
                PayloadJson = "{}",
                Status = QueueOutboxEventStatus.Processing,
                CreatedAtUtc = DateTime.UtcNow,
            };
            seed.QueueDispatchOutbox.Add(row);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        var proxy = new Mock<IClientProxy>();
        proxy
            .Setup(client => client.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients
            .Setup(client => client.Group(It.IsAny<string>()))
            .Returns(proxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(context => context.Clients).Returns(clients.Object);
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .BuildServiceProvider();
        await using (provider)
        {
            var membershipNotifier = new QueueSubscriptionMembershipNotifier(
                hub.Object,
                NullLogger<QueueSubscriptionMembershipNotifier>.Instance);
            var publisher = new QueueOutboxPublisherService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                hub.Object,
                NullLogger<QueueOutboxPublisherService>.Instance,
                membershipNotifier);

            await publisher.ProcessSingleEventAsync(row, CancellationToken.None);
        }

        proxy.Verify(client => client.SendCoreAsync(
            "queueresourceschanged",
            It.IsAny<object?[]>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task JobCompletion_MultiCopyRequeue_WritesNonMembershipEventAndSkipsHint()
    {
        // #1731 PR #1741 review (Bishop, round 2): the tests above seed synthetic outbox
        // rows directly, which only proves the PUBLISHER's string match -- not that the
        // real PRODUCER (PrintJobCompletionService) actually stays aligned with the
        // "EventTypeJobCompleted only when the job truly exits the active set" contract.
        // For a multi-copy job with CompletedCopies < Copies, MarkCurrentJobAsCompletedAsync
        // sets the job's status back to Queued (still active) rather than Completed, so the
        // producer must write EventTypeJobCopyCompleted (not EventTypeJobCompleted) or the
        // publisher would wrongly re-fire the membership-discovery hint for an in-set
        // transition. This test exercises the real production completion path end-to-end
        // against a persisted multi-copy job, then feeds the REAL resulting outbox row
        // through the REAL QueueOutboxPublisherService + QueueSubscriptionMembershipNotifier.
        // Copies is an immutable calibration provenance field once persisted, so the
        // multi-copy shape must be set at creation time (copies: 2) rather than mutated
        // afterward — see AppDbContext.EnsureCalibrationJobFieldsAreImmutable.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, copies: 2);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "multi-copy-file.gcode");

        await using AppDbContext completeCtx = CreateContext();
        bool completed = await CreateCompletionService(completeCtx).MarkCurrentJobAsCompletedAsync(
            fixture.PrinterId,
            "complete",
            new PrinterTerminalObservation(claim.Attempt.BackendFileName, claim.Attempt.Id));

        completed.Should().BeTrue();

        // Assert: the persisted job actually requeued for the next copy, not completed.
        await using AppDbContext verify = CreateContext();
        PrintJob persistedJob = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        persistedJob.Status.Should().Be(
            PrintJobStatus.Queued,
            "one of two copies finished -- the job must requeue for the next copy, not exit the active set");
        persistedJob.CompletedCopies.Should().Be(1);

        // Assert: the REAL producer wrote the non-membership-changing event type for this
        // in-set transition, not EventTypeJobCompleted.
        QueueDispatchOutbox completionEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId)
            .OrderByDescending(e => e.Sequence)
            .FirstAsync();
        completionEvent.EventType.Should().Be(QueueLifecycleEventWriter.EventTypeJobCopyCompleted);
        completionEvent.EventType.Should().NotBe(QueueLifecycleEventWriter.EventTypeJobCompleted);

        // Feed the REAL outbox row through the REAL publisher + membership notifier and
        // confirm the discovery hint is correctly skipped for this in-set transition.
        var proxy = new Mock<IClientProxy>();
        proxy
            .Setup(client => client.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients
            .Setup(client => client.Group(It.IsAny<string>()))
            .Returns(proxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(context => context.Clients).Returns(clients.Object);
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .BuildServiceProvider();
        await using (provider)
        {
            var membershipNotifier = new QueueSubscriptionMembershipNotifier(
                hub.Object,
                NullLogger<QueueSubscriptionMembershipNotifier>.Instance);
            var publisher = new QueueOutboxPublisherService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                hub.Object,
                NullLogger<QueueOutboxPublisherService>.Instance,
                membershipNotifier);

            await publisher.ProcessSingleEventAsync(completionEvent, CancellationToken.None);
        }

        proxy.Verify(
            client => client.SendCoreAsync(
                "queueresourceschanged",
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()),
            Times.Never,
            "a multi-copy requeue-to-Queued transition does not change the caller's active jobIds/projectIds snapshot");
    }

    private static bool IsExpectedQueueEnvelope(
        object?[] arguments,
        Guid calibrationAttemptId)
    {
        return arguments is [QueueEventEnvelope envelope] &&
               envelope.SchemaVersion == QueueEventSchemaVersions.Current &&
               envelope.CalibrationAttemptId == calibrationAttemptId;
    }

    // =========================================================================
    // Durable command consumer outcome semantics
    // =========================================================================

    [Theory]
    [InlineData(BackendStartStatus.Accepted)]
    [InlineData(BackendStartStatus.AlreadyStarted)]
    [Trait("Category", "Unit")]
    public void Consumer_OnlyConfirmedOutcomesMayBePublished(BackendStartStatus status)
    {
        // The consumer marks Published only for confirmed-accepted commands. This asserts
        // the typed contract the consumer switches on.
        var outcome = new BackendStartOutcome(status, Guid.NewGuid(), null, null);
        outcome.Status.Should().BeOneOf(BackendStartStatus.Accepted, BackendStartStatus.AlreadyStarted);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Consumer_UnknownOutcomeCarriesAttemptForReconciliation()
    {
        Guid attemptId = Guid.NewGuid();
        BackendStartOutcome outcome = BackendStartOutcome.Unknown("network reset", attemptId);

        outcome.Status.Should().Be(BackendStartStatus.Unknown);
        outcome.AttemptId.Should().Be(attemptId, "the reconciler needs the attempt identity");
        outcome.ErrorCode.Should().Be("backend_outcome_unknown");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_SlowDispatchesReachDeadline_DefersRemainingCommands()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(3);
        var clock = new ManualTimeProvider();
        var dispatched = new List<Guid>();
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((string jobId, string _, string _, CancellationToken _) =>
            {
                dispatched.Add(Guid.Parse(jobId));
                clock.Advance(
                    BackendStartCommandConsumerService.IterationDeadline -
                    DefaultBackendTimeoutValues.FileUploadTimeout -
                    BackendStartCommandConsumerService.DispatchCompletionMargin +
                    TimeSpan.FromSeconds(1));
                return Task.FromResult(BackendStartOutcome.Accepted(Guid.NewGuid()));
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

        dispatched.Should().Equal(commands.Take(1).Select(command => command.JobId));
        await using AppDbContext verify = CreateContext();
        List<QueueOutboxEventStatus> statuses = await verify.QueueDispatchOutbox
            .Where(command => commands.Select(candidate => candidate.EventId).Contains(command.Id))
            .OrderBy(command => command.Sequence)
            .Select(command => command.Status)
            .ToListAsync();
        statuses.Should().Equal(
            QueueOutboxEventStatus.Published,
            QueueOutboxEventStatus.Pending,
            QueueOutboxEventStatus.Pending);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_ExactlyMinimumWindowRemaining_DispatchesNextCommand()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(2);
        var clock = new ManualTimeProvider();
        var dispatched = new List<Guid>();
        bool secondDispatchCancelled = true;
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((string jobId, string _, string _, CancellationToken ct) =>
            {
                dispatched.Add(Guid.Parse(jobId));
                if (dispatched.Count == 1)
                {
                    clock.Advance(
                        BackendStartCommandConsumerService.IterationDeadline -
                        DefaultBackendTimeoutValues.FileUploadTimeout -
                        BackendStartCommandConsumerService.DispatchCompletionMargin);
                }
                else
                {
                    clock.Advance(DefaultBackendTimeoutValues.FileUploadTimeout);
                    secondDispatchCancelled = ct.IsCancellationRequested;
                }

                return Task.FromResult(BackendStartOutcome.Accepted(Guid.NewGuid()));
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

        dispatched.Should().Equal(commands.Select(command => command.JobId));
        secondDispatchCancelled.Should().BeFalse();
        await using AppDbContext verify = CreateContext();
        (await verify.QueueDispatchOutbox
                .Where(command =>
                    commands.Select(candidate => candidate.EventId).Contains(command.Id))
                .Select(command => command.Status)
                .ToListAsync())
            .Should().OnlyContain(status => status == QueueOutboxEventStatus.Published);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_DeferredCommands_NextIterationDispatchesInOrderOnce()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(4);
        var clock = new ManualTimeProvider();
        var dispatched = new List<Guid>();
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((string jobId, string _, string _, CancellationToken _) =>
            {
                dispatched.Add(Guid.Parse(jobId));
                clock.Advance(
                    BackendStartCommandConsumerService.IterationDeadline -
                    DefaultBackendTimeoutValues.FileUploadTimeout -
                    BackendStartCommandConsumerService.DispatchCompletionMargin +
                    TimeSpan.FromSeconds(1));
                return Task.FromResult(BackendStartOutcome.Accepted(Guid.NewGuid()));
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        dispatched.Should().Equal(commands.Take(1).Select(command => command.JobId));

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

        dispatched.Should().Equal(commands.Select(command => command.JobId));
        dispatched.Should().OnlyHaveUniqueItems();
        await using AppDbContext verify = CreateContext();
        List<QueueOutboxEventStatus> statuses = await verify.QueueDispatchOutbox
            .Where(command => commands.Select(candidate => candidate.EventId).Contains(command.Id))
            .OrderBy(command => command.Sequence)
            .Select(command => command.Status)
            .ToListAsync();
        statuses.Should().OnlyContain(status => status == QueueOutboxEventStatus.Published);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_PreDispatchDeadline_RearmsWithBackoffBelowFenceBudget()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(2, withBedClearRecords: true);
        var clock = new ManualTimeProvider();
        DateTime expectedRetryAfter =
            (clock.GetUtcNow() +
             BackendStartCommandConsumerService.IterationDeadline +
             TimeSpan.FromSeconds(15)).UtcDateTime;
        bool deadlineCancellationObserved = false;
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string _, CancellationToken ct) =>
            {
                clock.Advance(BackendStartCommandConsumerService.IterationDeadline);
                deadlineCancellationObserved = ct.IsCancellationRequested;
                return Task.FromCanceled<BackendStartOutcome>(ct);
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        long started = clock.GetTimestamp();
        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        TimeSpan elapsed = clock.GetElapsedTime(started);

        deadlineCancellationObserved.Should().BeTrue();
        elapsed.Should().Be(BackendStartCommandConsumerService.IterationDeadline);
        management.Verify(service => service.DispatchJobWithAckAsync(
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Once);
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox
            .OrderBy(candidate => candidate.Sequence)
            .FirstAsync();
        command.Status.Should().Be(QueueOutboxEventStatus.Pending);
        command.RetryAfterUtc.Should().Be(expectedRetryAfter);
        BedClearCommandRecord bedClearCommand = await verify.BedClearCommandRecords
            .SingleAsync(candidate => candidate.OutboxEventId == commands[0].EventId);
        bedClearCommand.Status.Should().Be(BedClearCommandStatus.Pending);
    }

    [Fact]
    public void BackendStartConsumer_ConfiguredUploadTimeoutConsumesIterationDeadline_IsRejected()
    {
        var options = Options.Create(new BackendTimeoutSettings
        {
            FileUploadTimeoutSeconds = 310,
        });

        Action construct = () => _ = new BackendStartCommandConsumerService(
            Mock.Of<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            options);

        construct.Should().Throw<OptionsValidationException>()
            .WithMessage("*FileUploadTimeoutSeconds*310-second*");
    }

    [Fact]
    public void BackendStartConsumer_ConfiguredUploadTimeoutAtExactBoundary_IsAccepted()
    {
        var options = Options.Create(new BackendTimeoutSettings
        {
            FileUploadTimeoutSeconds = 309,
        });

        Action construct = () => _ = new BackendStartCommandConsumerService(
            Mock.Of<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            options);

        construct.Should().NotThrow();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_ConfiguredUploadTimeoutControlsDispatchAdmission()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(2);
        var clock = new ManualTimeProvider();
        var dispatched = new List<Guid>();
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((string jobId, string _, string _, CancellationToken _) =>
            {
                dispatched.Add(Guid.Parse(jobId));
                clock.Advance(TimeSpan.FromSeconds(1));
                return Task.FromResult(BackendStartOutcome.Accepted(Guid.NewGuid()));
            });
        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var logger = new Mock<ILogger<BackendStartCommandConsumerService>>();
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            logger.Object,
            Options.Create(new BackendTimeoutSettings
            {
                FileUploadTimeoutSeconds = 309,
            }),
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

        dispatched.Should().Equal(commands[0].JobId);
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox deferred = await verify.QueueDispatchOutbox
            .SingleAsync(command => command.Id == commands[1].EventId);
        deferred.Status.Should().Be(QueueOutboxEventStatus.Pending);
        deferred.AttemptCount.Should().Be(0);
        logger.Verify(
            candidate => candidate.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) =>
                    state.ToString()!.Contains(
                        "Iteration deadline window exhausted",
                        StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_RepeatedPreDispatchDeadlines_DoNotStarveAndDeadLetterAtCeiling()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(2, withBedClearRecords: true);
        var clock = new ManualTimeProvider();
        var dispatched = new List<Guid>();
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns((string jobId, string _, string _, CancellationToken ct) =>
            {
                Guid parsedJobId = Guid.Parse(jobId);
                dispatched.Add(parsedJobId);
                if (parsedJobId == commands[0].JobId)
                {
                    clock.Advance(BackendStartCommandConsumerService.IterationDeadline);
                    return Task.FromCanceled<BackendStartOutcome>(ct);
                }

                return Task.FromResult(BackendStartOutcome.Accepted(Guid.NewGuid()));
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        dispatched.Should().Equal(commands[0].JobId, commands[1].JobId);
        await using (AppDbContext secondIteration = CreateContext())
        {
            QueueDispatchOutbox offender = await secondIteration.QueueDispatchOutbox
                .SingleAsync(command => command.Id == commands[0].EventId);
            offender.Status.Should().Be(QueueOutboxEventStatus.Pending);
            offender.AttemptCount.Should().Be(1);
        }

        DateTime attemptTwoStarted = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromDays(1));
        attemptTwoStarted += TimeSpan.FromDays(1);
        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        await using (AppDbContext attemptTwo = CreateContext())
        {
            QueueDispatchOutbox offender = await attemptTwo.QueueDispatchOutbox
                .SingleAsync(command => command.Id == commands[0].EventId);
            offender.RetryAfterUtc.Should().Be(
                attemptTwoStarted +
                BackendStartCommandConsumerService.IterationDeadline +
                TimeSpan.FromSeconds(30));
        }

        DateTime attemptThreeStarted = clock.GetUtcNow().UtcDateTime;
        clock.Advance(TimeSpan.FromDays(1));
        attemptThreeStarted += TimeSpan.FromDays(1);
        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        await using (AppDbContext attemptThree = CreateContext())
        {
            QueueDispatchOutbox offender = await attemptThree.QueueDispatchOutbox
                .SingleAsync(command => command.Id == commands[0].EventId);
            offender.RetryAfterUtc.Should().Be(
                attemptThreeStarted +
                BackendStartCommandConsumerService.IterationDeadline +
                TimeSpan.FromSeconds(60));
        }

        for (int attempt = 4; attempt <= 10; attempt++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        }

        dispatched.Count(jobId => jobId == commands[0].JobId).Should().Be(10);
        dispatched.Count(jobId => jobId == commands[1].JobId).Should().Be(1);
        await using AppDbContext verify = CreateContext();
        List<QueueDispatchOutbox> rows = await verify.QueueDispatchOutbox
            .Where(command =>
                commands.Select(candidate => candidate.EventId).Contains(command.Id))
            .OrderBy(command => command.Sequence)
            .ToListAsync();
        rows[0].Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        rows[0].AttemptCount.Should().Be(10);
        rows[0].RetryAfterUtc.Should().BeNull();
        rows[1].Status.Should().Be(QueueOutboxEventStatus.Published);
        BedClearCommandRecord bedClearCommand = await verify.BedClearCommandRecords
            .SingleAsync(candidate => candidate.OutboxEventId == commands[0].EventId);
        bedClearCommand.Status.Should().Be(BedClearCommandStatus.Rejected);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_ShutdownCancellation_LeavesCommandProcessing()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(1);
        await AssertShutdownCancellationThrowsAsync();

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox
            .SingleAsync(candidate => candidate.Id == commands[0].EventId);
        command.Status.Should().Be(QueueOutboxEventStatus.Processing);
        command.FailureCode.Should().BeNull();
    }

    private async Task AssertShutdownCancellationThrowsAsync()
    {
        using var stopping = new CancellationTokenSource();
        var management = new Mock<IPrintJobManagementService>();
        var logger = new Mock<ILogger<BackendStartCommandConsumerService>>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Callback(stopping.Cancel)
            .ThrowsAsync(new OperationCanceledException());

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            logger.Object,
            DefaultBackendTimeoutSettings);

        OperationCanceledException? thrown = null;
        try
        {
            await consumer.ProcessPendingCommandsAsync(stopping.Token);
        }
        catch (OperationCanceledException ex)
        {
            thrown = ex;
        }

        thrown.Should().NotBeNull();
        logger.Verify(
            candidate => candidate.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((state, _) =>
                    state.ToString()!.Contains(
                        "Execution cancelled (shutdown)",
                        StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_NonCancellationFaultAtDeadline_PersistsUnknownOutcome()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(1);
        var clock = new ManualTimeProvider();
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                clock.Advance(BackendStartCommandConsumerService.IterationDeadline);
                throw new InvalidOperationException("provider response failed");
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox
            .SingleAsync(candidate => candidate.Id == commands[0].EventId);
        command.Status.Should().Be(QueueOutboxEventStatus.Processing);
        command.FailureCode.Should().Be("backend_outcome_unknown");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_OutcomePersistenceDeadline_UsesFreshExactWindow()
    {
        IReadOnlyList<(Guid EventId, Guid JobId)> commands =
            await SeedBackendStartCommandsAsync(1);
        var clock = new ManualTimeProvider();
        var interceptor = new DeadlineSaveChangesInterceptor(clock);
        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                clock.Advance(BackendStartCommandConsumerService.IterationDeadline);
                interceptor.Arm();
                return Task.FromResult(BackendStartOutcome.Accepted(Guid.NewGuid()));
            });

        await using ServiceProvider provider = CreateBackendStartConsumerProvider(
            management.Object,
            interceptor);
        var consumer = new BackendStartCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<BackendStartCommandConsumerService>.Instance,
            DefaultBackendTimeoutSettings,
            timeProvider: clock);

        await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

        interceptor.InitiallyCancelled.Should().BeFalse();
        interceptor.CancelledOneTickBeforeDeadline.Should().BeFalse();
        interceptor.CancelledAtDeadline.Should().BeTrue();
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox
            .SingleAsync(candidate => candidate.Id == commands[0].EventId);
        command.Status.Should().Be(QueueOutboxEventStatus.Processing);
        command.FailureCode.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_RealManagementDeadlineAfterClaim_PersistsUnknown()
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-deadline-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(seed, withAck: true);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
            }

            var clock = new ManualTimeProvider();
            Guid attemptId = Guid.NewGuid();
            var attempt = new QueueDispatchAttempt
            {
                Id = attemptId,
                PrintJobId = fixture.JobId,
                PrinterId = fixture.PrinterId,
                AttemptNumber = 1,
                ActorSubject = "deadline-test",
                StartPathKind = "BedClear",
                BackendFileName = "calibration.gcode",
                ClaimedAtUtc = DateTime.UtcNow,
            };
            var claim = new Mock<IDispatchClaimService>();
            claim.Setup(service => service.AcquireClaimAsync(
                    It.IsAny<DispatchClaimRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(DispatchClaimResult.Ok(attempt));
            claim.Setup(service => service.RecordBackendCallStartedAsync(
                    attemptId,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);
            bool cleanupInitiallyCancelled = true;
            bool cleanupCancelledOneTickBeforeDeadline = true;
            bool cleanupCancelledAtDeadline = false;
            claim.Setup(service => service.RecordDispatchExceptionAsync(
                    attemptId,
                    "dispatch_cancelled",
                    It.IsAny<CancellationToken>()))
                .Returns((Guid _, string _, CancellationToken ct) =>
                {
                    cleanupInitiallyCancelled = ct.IsCancellationRequested;
                    clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
                    cleanupCancelledOneTickBeforeDeadline = ct.IsCancellationRequested;
                    clock.Advance(TimeSpan.FromTicks(1));
                    cleanupCancelledAtDeadline = ct.IsCancellationRequested;
                    return Task.FromCanceled<DispatchExceptionDisposition>(ct);
                });
            var printers = new Mock<IPrintersService>();
            bool dispatchCancellationObserved = false;
            printers.Setup(service => service.UploadAndStartPrintAsync(
                    fixture.PrinterId,
                    attempt.BackendFileName,
                    It.IsAny<Stream>(),
                    It.IsAny<IProgress<UploadAndPrintStage>?>(),
                    It.IsAny<CancellationToken>()))
                .Returns((
                    Guid _,
                    string _,
                    Stream _,
                    IProgress<UploadAndPrintStage>? _,
                    CancellationToken ct) =>
                {
                    clock.Advance(BackendStartCommandConsumerService.IterationDeadline);
                    dispatchCancellationObserved = ct.IsCancellationRequested;
                    return Task.FromCanceled<UploadAndPrintResult>(ct);
                });
            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            await using AppDbContext managementContext = CreateContext();
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers.Object,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claim.Object,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator(),
                timeProvider: clock);
            await using ServiceProvider provider = CreateBackendStartConsumerProvider(
                management);
            var consumer = new BackendStartCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendStartCommandConsumerService>.Instance,
                DefaultBackendTimeoutSettings,
                timeProvider: clock);
            long started = clock.GetTimestamp();
            await consumer.ProcessPendingCommandsAsync(CancellationToken.None);

            dispatchCancellationObserved.Should().BeTrue();
            cleanupInitiallyCancelled.Should().BeFalse();
            cleanupCancelledOneTickBeforeDeadline.Should().BeFalse();
            cleanupCancelledAtDeadline.Should().BeTrue();
            clock.GetElapsedTime(started).Should().Be(
                BackendStartCommandConsumerService.IterationDeadline +
                TimeSpan.FromSeconds(4));
            await using AppDbContext verify = CreateContext();
            QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
                evt => evt.EventType ==
                    BedClearAcknowledgementService.BackendStartCommandEventType);
            command.Status.Should().Be(QueueOutboxEventStatus.Processing);
            command.FailureCode.Should().Be("backend_outcome_unknown");
            command.RetryAfterUtc.Should().BeNull();
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task DispatchJobWithAckAsync_PostDispatchCleanup_UsesFreshExactWindow(
        bool backendAccepted)
    {
        string storageRoot = Path.Join(
            AppContext.BaseDirectory,
            $"queue-cleanup-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(storageRoot, "gcode"));
        try
        {
            Fixture fixture;
            await using (AppDbContext seed = CreateContext())
            {
                fixture = await SeedCalibrationAsync(seed, withAck: true);
                GcodeFile gcode = await seed.GcodeFiles.SingleAsync(
                    file => file.Id == fixture.GcodeId);
                await File.WriteAllBytesAsync(
                    Path.Join(storageRoot, "gcode", gcode.FileName),
                    AuthoritativeGcodeBytes);
            }

            var clock = new ManualTimeProvider();
            Guid attemptId = Guid.NewGuid();
            var attempt = new QueueDispatchAttempt
            {
                Id = attemptId,
                PrintJobId = fixture.JobId,
                PrinterId = fixture.PrinterId,
                AttemptNumber = 1,
                ActorSubject = "cleanup-test",
                StartPathKind = "BedClear",
                BackendFileName = "calibration.gcode",
                ClaimedAtUtc = DateTime.UtcNow,
            };
            bool cleanupInitiallyCancelled = true;
            bool cleanupCancelledOneTickBeforeDeadline = true;
            bool cleanupCancelledAtDeadline = false;

            Task<T> ObserveCleanupDeadlineAsync<T>(
                CancellationToken cancellationToken)
            {
                cleanupInitiallyCancelled = cancellationToken.IsCancellationRequested;
                clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
                cleanupCancelledOneTickBeforeDeadline =
                    cancellationToken.IsCancellationRequested;
                clock.Advance(TimeSpan.FromTicks(1));
                cleanupCancelledAtDeadline = cancellationToken.IsCancellationRequested;
                return Task.FromCanceled<T>(cancellationToken);
            }

            var claim = new Mock<IDispatchClaimService>();
            claim.Setup(service => service.AcquireClaimAsync(
                    It.IsAny<DispatchClaimRequest>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(DispatchClaimResult.Ok(attempt));
            claim.Setup(service => service.RecordBackendCallStartedAsync(
                    attemptId,
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            var printers = new Mock<IPrintersService>();
            if (backendAccepted)
            {
                printers.Setup(service => service.UploadAndStartPrintAsync(
                        fixture.PrinterId,
                        attempt.BackendFileName,
                        It.IsAny<Stream>(),
                        It.IsAny<IProgress<UploadAndPrintStage>?>(),
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(UploadAndPrintResult.Ok("accepted-cleanup-test"));
                claim.Setup(service => service.RecordBackendAcceptedAsync(
                        attemptId,
                        "accepted-cleanup-test",
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(true);
                claim.Setup(service => service.RecordPostAcceptCompletedAsync(
                        attemptId,
                        It.IsAny<CancellationToken>()))
                    .Returns((Guid _, CancellationToken cancellationToken) =>
                        ObserveCleanupDeadlineAsync<bool>(cancellationToken));
            }
            else
            {
                printers.Setup(service => service.UploadAndStartPrintAsync(
                        fixture.PrinterId,
                        attempt.BackendFileName,
                        It.IsAny<Stream>(),
                        It.IsAny<IProgress<UploadAndPrintStage>?>(),
                        It.IsAny<CancellationToken>()))
                    .ThrowsAsync(new InvalidOperationException("provider failed"));
                claim.Setup(service => service.RecordDispatchExceptionAsync(
                        attemptId,
                        "dispatch_exception",
                        It.IsAny<CancellationToken>()))
                    .Returns((Guid _, string _, CancellationToken cancellationToken) =>
                        ObserveCleanupDeadlineAsync<DispatchExceptionDisposition>(
                            cancellationToken));
            }

            var storage = new Mock<IStoragePathService>();
            storage.Setup(service => service.GetGcodeStorageDirectory())
                .Returns(storageRoot);
            await using AppDbContext managementContext = CreateContext();
            var management = new PrintJobManagementService(
                new EfPrintJobManagementRepository(managementContext),
                NullLogger<PrintJobManagementService>.Instance,
                printers.Object,
                storage.Object,
                CreateHubContext(),
                Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(),
                dispatchClaimService: claim.Object,
                appDbContext: managementContext,
                outboxSequenceAllocator: new DbOutboxSequenceAllocator(),
                timeProvider: clock);

            BackendStartOutcome outcome = await management.DispatchJobWithAckAsync(
                fixture.JobId.ToString(),
                "cleanup-test",
                fixture.AckKey,
                CancellationToken.None);

            cleanupInitiallyCancelled.Should().BeFalse();
            cleanupCancelledOneTickBeforeDeadline.Should().BeFalse();
            cleanupCancelledAtDeadline.Should().BeTrue();
            outcome.Status.Should().Be(
                backendAccepted
                    ? BackendStartStatus.Accepted
                    : BackendStartStatus.Unknown);
        }
        finally
        {
            if (Directory.Exists(storageRoot))
            {
                Directory.Delete(storageRoot, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BackendStartConsumer_TerminalRejection_RejectsCommandReplayRecord()
    {
        Fixture fixture;
        await using (AppDbContext seed = CreateContext())
        {
            fixture = await SeedCalibrationAsync(seed, withAck: true);
        }

        var management = new Mock<IPrintJobManagementService>();
        management.Setup(service => service.DispatchJobWithAckAsync(
                fixture.JobId.ToString(),
                It.IsAny<string>(),
                fixture.AckKey,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendStartOutcome.Rejected(
                "claim_denied",
                "The claim is no longer dispatchable."));
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddSingleton(management.Object)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendStartCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendStartCommandConsumerService>.Instance,
                DefaultBackendTimeoutSettings);
            await consumer.ProcessPendingCommandsAsync(CancellationToken.None);
        }

        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox command = await verify.QueueDispatchOutbox.SingleAsync(
            evt => evt.EventType ==
                BedClearAcknowledgementService.BackendStartCommandEventType);
        BedClearCommandRecord record = await verify.BedClearCommandRecords.SingleAsync(
            candidate => candidate.OutboxEventId == command.Id);
        command.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        record.Status.Should().Be(BedClearCommandStatus.Rejected);
    }

    // =========================================================================
    // Concurrency / lifecycle: terminal completion releases lease
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalCleanup_Completed_ReleasesLeaseAndNextClaimSucceeds()
    {
        // claim → backend accepted → job completed → next claim on same printer must succeed
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        // Step 1: Acquire claim
        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimService claimSvc = CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimSvc.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        // Step 2: Backend accepted (advances to Printing, preserves lease)
        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "backend-job-1");

        // Step 3: Completion service marks job completed — must atomically release the lease.
        await using AppDbContext completeCtx = CreateContext();
        bool completed = await CreateCompletionService(completeCtx)
            .MarkCurrentJobAsCompletedAsync(
                fixture.PrinterId,
                "complete",
                new PrinterTerminalObservation(
                    claim.Attempt.BackendFileName,
                    claim.Attempt.Id));
        completed.Should().BeTrue();

        // Step 4: Dispatch state must have no active lease.
        await using AppDbContext verify = CreateContext();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        state.ActiveJobId.Should().BeNull("completing a job must release the ActiveJobId lease");
        state.ActiveDispatchAttemptId.Should().BeNull("completing a job must release the ActiveDispatchAttemptId");

        // Step 5: An ad-hoc claim on the same printer must now succeed (lease is free).
        await using AppDbContext ctx2 = CreateContext();
        DispatchClaimResult unblocked = await CreateClaim(ctx2, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "PrinterFile", "next.gcode"));
        unblocked.Success.Should().BeTrue("after completion the printer lease must be free for a new start");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalCleanup_Failed_ReleasesLeaseAndNextClaimSucceeds()
    {
        // claim → backend accepted → job failed → next claim must succeed
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimService claimSvc = CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimSvc.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "backend-job-2");

        await using AppDbContext failCtx = CreateContext();
        bool failed = await CreateCompletionService(failCtx)
            .MarkCurrentJobAsFailedAsync(
                fixture.PrinterId,
                "nozzle clog",
                new PrinterTerminalObservation(
                    claim.Attempt.BackendFileName,
                    claim.Attempt.Id));
        failed.Should().BeTrue();

        await using AppDbContext verify = CreateContext();
        PrinterDispatchState state = await verify.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        state.ActiveJobId.Should().BeNull("failing a job must release the ActiveJobId lease");
        state.ActiveDispatchAttemptId.Should().BeNull("failing a job must release the ActiveDispatchAttemptId");
        PrintJob failedJob = await verify.PrintJobs.SingleAsync(
            job => job.Id == fixture.JobId);
        failedJob.Status.Should().Be(PrintJobStatus.Failed);
        QueueDispatchAttempt acceptedAttempt = await verify.QueueDispatchAttempts
            .SingleAsync(attempt => attempt.Id == claim.Attempt!.Id);
        acceptedAttempt.Outcome.Should().Be(
            DispatchAttemptOutcome.Accepted,
            "a later print failure does not change the fact that the start was accepted");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalCallback_DelayedOldAttempt_DoesNotCompleteNewerJob()
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: true);
        DispatchClaimService claimService = CreateClaim(
            context,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult oldClaim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        await claimService.RecordBackendAcceptedAsync(
            oldClaim.Attempt!.Id,
            oldClaim.Attempt.BackendFileName);

        context.ChangeTracker.Clear();
        PrintJob oldJob = await context.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        oldJob.Status = PrintJobStatus.Completed;
        oldJob.ActualEndTime = DateTime.UtcNow;
        Guid newerJobId = Guid.NewGuid();
        Guid newerAttemptId = Guid.NewGuid();
        context.PrintJobs.Add(new PrintJob
        {
            Id = newerJobId,
            Name = "newer.gcode",
            AssignedPrinterId = fixture.PrinterId,
            Status = PrintJobStatus.Printing,
            JobKind = JobKind.Standard,
            Priority = (int)PrintJobPriority.Normal,
            QueuePosition = 99,
            ActualStartTime = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        });
        context.QueueDispatchAttempts.Add(new QueueDispatchAttempt
        {
            Id = newerAttemptId,
            PrintJobId = newerJobId,
            PrinterId = fixture.PrinterId,
            PrinterConfigRevision = 1,
            AttemptNumber = 1,
            ActorSubject = "operator-2",
            StartPathKind = "Manual",
            ClaimedAtUtc = DateTime.UtcNow,
            BackendAcceptedAtUtc = DateTime.UtcNow,
            Outcome = DispatchAttemptOutcome.Accepted,
            BackendFileName = "newer.gcode",
            BackendCallPhase = DispatchBackendCallPhase.PostAccept,
            UpdatedAtUtc = DateTime.UtcNow,
        });
        PrinterDispatchState state = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        state.ActiveJobId = newerJobId;
        state.ActiveDispatchAttemptId = newerAttemptId;
        await context.SaveChangesAsync();

        bool completed = await CreateCompletionService(context)
            .MarkCurrentJobAsCompletedAsync(
                fixture.PrinterId,
                "complete",
                new PrinterTerminalObservation(
                    oldClaim.Attempt.BackendFileName,
                    oldClaim.Attempt.Id));

        completed.Should().BeFalse();
        context.ChangeTracker.Clear();
        PrintJob newerJob = await context.PrintJobs.SingleAsync(
            candidate => candidate.Id == newerJobId);
        state = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        newerJob.Status.Should().Be(PrintJobStatus.Printing);
        state.ActiveDispatchAttemptId.Should().Be(newerAttemptId);
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(DispatchAttemptOutcome.Unknown, false, false)]
    [InlineData(DispatchAttemptOutcome.Unknown, true, false)]
    [InlineData(DispatchAttemptOutcome.InProgress, false, false)]
    [InlineData(DispatchAttemptOutcome.InProgress, true, false)]
    [InlineData(DispatchAttemptOutcome.Accepted, false, true)]
    public async Task TerminalCallback_SameFileNameOnly_CreditsOnlyConfirmedAttempt(
        DispatchAttemptOutcome outcome,
        bool withAttemptId,
        bool expectedCompleted)
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: true);
        DispatchClaimResult claim = await CreateClaim(
                context,
                DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        context.ChangeTracker.Clear();
        QueueDispatchAttempt attempt = await context.QueueDispatchAttempts.SingleAsync(
            candidate => candidate.Id == claim.Attempt!.Id);
        attempt.Outcome = outcome;
        await context.SaveChangesAsync();

        // Dispatch file names are reused across attempts, so a name-only callback may belong to
        // an earlier same-name print; it must not settle an attempt whose start is unconfirmed.
        bool completed = await CreateCompletionService(context)
            .MarkCurrentJobAsCompletedAsync(
                fixture.PrinterId,
                "complete",
                new PrinterTerminalObservation(attempt.BackendFileName, withAttemptId ? attempt.Id : null));

        completed.Should().Be(expectedCompleted);
        context.ChangeTracker.Clear();
        PrinterDispatchState state = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        if (expectedCompleted)
        {
            state.ActiveDispatchAttemptId.Should().BeNull();
        }
        else
        {
            state.ActiveDispatchAttemptId.Should().Be(attempt.Id);
            PrintJob job = await context.PrintJobs.SingleAsync(
                candidate => candidate.Id == fixture.JobId);
            job.Status.Should().NotBe(PrintJobStatus.Completed);
        }
    }

    // =========================================================================
    // Concurrency / lifecycle: mutual exclusion ad-hoc vs queue
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task MutualExclusion_AdHocVsQueue_AdHocInFlightBlocksQueueClaim()
    {
        // An active ad-hoc claim must prevent a queue claim on the same printer.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        // Ad-hoc claim first.
        await using AppDbContext adHocCtx = CreateContext();
        DispatchClaimResult adHocResult = await CreateClaim(adHocCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "SliceBridge", "file.gcode"));
        adHocResult.Success.Should().BeTrue(adHocResult.ErrorDetail);

        // Queue claim on the same printer must now fail with printer_busy_active.
        await using AppDbContext queueCtx = CreateContext();
        DispatchClaimResult queueResult = await CreateClaim(queueCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));

        queueResult.Success.Should().BeFalse("an ad-hoc claim must block a queue claim on the same printer");
        queueResult.ErrorCode.Should().Be("printer_busy_active");

        // Both operations must be audited.
        await using AppDbContext verify = CreateContext();
        (await verify.QueueOperationAudits.CountAsync(a =>
                a.Operation == QueueAuditOperations.AdHocStart &&
                a.Outcome == QueueAuditOutcomes.Success))
            .Should().BeGreaterThanOrEqualTo(1, "the granted ad-hoc start must be audited");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task MutualExclusion_QueueVsAdHoc_QueueClaimBlocksAdHoc()
    {
        // An active queue claim must prevent an ad-hoc claim on the same printer.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        // Queue claim first.
        await using AppDbContext queueCtx = CreateContext();
        DispatchClaimResult queueResult = await CreateClaim(queueCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        queueResult.Success.Should().BeTrue(queueResult.ErrorDetail);

        // Ad-hoc claim on the same printer must now fail.
        await using AppDbContext adHocCtx = CreateContext();
        DispatchClaimResult adHocResult = await CreateClaim(adHocCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "PrinterFile", "other.gcode"));

        adHocResult.Success.Should().BeFalse("a queue claim must block an ad-hoc claim on the same printer");
        adHocResult.ErrorCode.Should().Be("printer_busy_active");
    }

    // =========================================================================
    // Telemetry "Complete" accepted only with a valid printer-level bed-clear confirmation
    // =========================================================================

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("operator-1")]
    [InlineData(QueueActorIdentity.AutoDispatch)]
    public async Task CompleteTelemetry_WithValidPrinterConfirmation_ClaimsForAnyRequester(string requestingActor)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-2", DateTime.UtcNow.AddMinutes(-1), previousPrint);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, requestingActor, "Manual", null, null, null));

        result.Success.Should().BeTrue(result.ErrorDetail);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_ConfirmationWithoutAnyTerminalPrint_Claims()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), confirmedAfterPrintJobId: null);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeTrue(result.ErrorDetail);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_ReadyPreflightSpanningAbort_CannotRestoreClearance()
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false);
        Guid id = fixture.PrinterId;
        (await db.Printers.SingleAsync()).AutoDispatchEnabled = true;
        (await db.PrintJobs.SingleAsync()).Status = PrintJobStatus.Queued;
        IPrinterStatusSnapshotReader reader = CompleteReader(id, DateTime.UtcNow.AddMinutes(-5));
        await SeedBedClearEvaluationAsync(db, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), null);
        byte[] reviewed = (await db.PrinterDispatchStates.SingleAsync()).RowVersion!;
        var preflight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var spool = new TaskCompletionSource<SpoolmanSpoolDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var spoolman = new Mock<ISpoolmanService>();
        spoolman.Setup(s => s.GetSpoolByIdAsync(SpoolId, It.IsAny<CancellationToken>()))
            .Callback(() => preflight.SetResult()).Returns(spool.Task);
        var sender = new Mock<IJobDispatchService>(MockBehavior.Strict);
        await using AppDbContext readyDb = CreateContext();
        var ready = new AutoDispatchService(readyDb, CreateHubContext(), NullLogger<AutoDispatchService>.Instance,
            spoolmanService: spoolman.Object, jobDispatchService: sender.Object, statusReader: reader);
        Task<AutoDispatchReadyResult> pending = ready.MarkReadyAsync(id, reviewed, false, "operator-2", null);
        Task first = await Task.WhenAny(preflight.Task, pending).WaitAsync(TimeSpan.FromSeconds(5));
        if (first == pending)
        {
            await pending;
            Assert.Fail("The Ready call did not reach filament preflight.");
        }

        var request = new DispatchClaimRequest(fixture.JobId, id, "operator-1", "Manual", null, null, null);
        DispatchClaimService claims = CreateClaim(db, reader);
        DispatchClaimResult claim = await claims.AcquireClaimAsync(request);
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "short-print")).Should().BeTrue();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(id, printers.Object, TimeProvider.System));
        (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        spool.SetResult(null);
        try
        {
            await pending;
            Assert.Fail("The earlier readiness review must be rejected.");
        }
        catch (QueueRevisionConflictException)
        {
            (await db.BedClearEvaluations.AnyAsync(e => e.AcknowledgedBySubject == "operator-2")).Should().BeFalse();
        }
        db.ChangeTracker.Clear();
        await AssertNeedsFreshClearanceAsync(db, fixture, reader);
        sender.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_RequeuedJob_NoLongerProjectsPendingBedClear(bool abort)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true, copies: 2);
        Guid id = fixture.PrinterId;
        PrintJobManagementService manager = CreateManagementService(db);
        (await manager.GetAllQueuedJobsAsync()).Single().HasPendingBedClear.Should().BeTrue();

        // A manual start can win before the pending exact-job command is consumed.
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(id));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", null, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "first-copy", "model.gcode")).Should().BeTrue();
        db.ChangeTracker.Clear();
        if (abort)
        {
            var printers = new Mock<IPrintersService>(MockBehavior.Strict);
            printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            JobQueueController controller = CreateJobQueueController(
                manager, Mock.Of<IBedClearAcknowledgementService>(), db,
                controls: CreateOperatorControls(id, printers.Object, TimeProvider.System));
            (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        }
        else
        {
            (await CreateCompletionService(db).MarkCurrentJobAsCompletedAsync(id, "finished",
                new PrinterTerminalObservation("model.gcode", claim.Attempt.Id))).Should().BeTrue();
        }

        await using AppDbContext saved = CreateContext();
        (await saved.PrintJobs.SingleAsync()).Status.Should().Be(PrintJobStatus.Queued);
        (await CreateManagementService(saved).GetAllQueuedJobsAsync()).Single().HasPendingBedClear.Should().BeFalse();
    }

    [Theory]
    [InlineData("history")]
    [InlineData("callback")]
    [InlineData("orphan")]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_IntermediateCopyBetweenPolls_InvalidatesClearance(string completion)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false, copies: 2);
        Guid id = fixture.PrinterId;
        (await db.Printers.SingleAsync()).AutoDispatchEnabled = true;
        PrinterDispatchState before = await db.PrinterDispatchStates.SingleAsync();
        before.AutoDispatchState = AutoDispatchState.Ready;
        before.BedPreConfirmed = true;
        IPrinterStatusSnapshotReader reader = CompleteReader(id, DateTime.UtcNow.AddMinutes(-5));
        await SeedBedClearEvaluationAsync(db, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), null);
        DispatchClaimService claims = CreateClaim(db, reader);
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", null, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        QueueDispatchAttempt attempt = claim.Attempt!;
        attempt.BackendJobId = "first-copy";
        await db.SaveChangesAsync();
        (await claims.RecordBackendCallStartedAsync(attempt.Id)).Should().BeTrue();
        if (completion == "history")
        {
            (await claims.RecordUnknownOutcomeAsync(attempt.Id, "response lost")).Should().BeTrue();
            var history = new HistoryJob
            {
                JobId = "first-copy",
                Filename = attempt.BackendFileName!,
                Status = "completed",
                StartTime = new DateTimeOffset(DateTime.SpecifyKind(attempt.ClaimedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds(),
            };
            var printers = CreateQuiescentHistoryProbe(id, history.JobId, null);
            printers.Setup(p => p.ProbeHistoryJobAsync(id, history.JobId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(HistoryJobProbeResult.Found(history));
            printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            JobQueueController controller = CreateJobQueueController(
                CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
                controls: CreateOperatorControls(id, printers.Object, TimeProvider.System));
            ObjectResult response = (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Subject;
            ReadResponseProperty(response, "warningCode").Should().Be("start_in_progress");
            await RunReconciliationAsync(printers.Object);
            printers.Verify(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            (await claims.RecordBackendAcceptedAsync(attempt.Id, "first-copy", "model.gcode")).Should().BeTrue();
            db.ChangeTracker.Clear();
            if (completion == "callback")
            {
                (await CreateCompletionService(db).MarkCurrentJobAsCompletedAsync(id, "finished",
                    new PrinterTerminalObservation("model.gcode", attempt.Id))).Should().BeTrue();
            }
            else
            {
                (await db.PrintJobs.SingleAsync()).ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
                await db.SaveChangesAsync();
                (await CreateCompletionService(db).SyncOrphanedPrintingJobsAsync(
                    printerId => FreshPrinterSnapshot(printerId, "Complete"), QueueActorIdentity.Scheduler)).Should().Be(1);
            }
        }

        db.ChangeTracker.Clear();
        PrintJob requeued = await db.PrintJobs.SingleAsync();
        requeued.Status.Should().Be(PrintJobStatus.Queued);
        requeued.CompletedCopies.Should().Be(1);
        (await db.JobStateHistories.AnyAsync(h => h.RetiredPrinterId == id)).Should().BeFalse();
        (await db.QueueDispatchOutbox.AnyAsync(e => e.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().BeFalse();
        await AssertStartupIntentAsync(db, id, expected: false);
        var sender = new Mock<IJobDispatchService>(MockBehavior.Strict);
        var gate = new AutoDispatchService(db, CreateHubContext(), NullLogger<AutoDispatchService>.Instance,
            jobDispatchService: sender.Object, statusReader: DispatchTestDoubles.OnlineIdleReader(id));
        await gate.TransitionToPendingReadyAsync(id);
        sender.VerifyNoOtherCalls();
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).AutoDispatchState.Should().Be(AutoDispatchState.PendingReady);
        await AssertNeedsFreshClearanceAsync(db, fixture, reader);
    }

    [Theory]
    [InlineData("callback", "missing")]
    [InlineData("callback", "unleased")]
    [InlineData("orphan", "missing")]
    [InlineData("orphan", "unleased")]
    [InlineData("orphan", "other-owner")]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_UnleasedIntermediateCopy_InvalidatesClearanceWithoutReleasingAnotherOwner(
        string completion, string ownership)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false, copies: 2);
        Guid id = fixture.PrinterId;
        PrintJob job;
        if (ownership == "other-owner")
        {
            var claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(id));
            DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, id, "operator-1", "Manual", null, null, null));
            claim.Success.Should().BeTrue(claim.ErrorDetail);
            (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "other-print")).Should().BeTrue();
            db.ChangeTracker.Clear();
            job = new PrintJob { Id = Guid.NewGuid(), AssignedPrinterId = id, Name = "legacy.gcode", Copies = 2 };
            db.PrintJobs.Add(job);
        }
        else
        {
            job = await db.PrintJobs.SingleAsync();
        }

        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        job.IsExternalPrint = true;
        job.ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        job.Status = PrintJobStatus.Printing;
        if (ownership == "missing")
        {
            db.PrinterDispatchStates.Remove(state);
        }
        else
        {
            state.AutoDispatchState = AutoDispatchState.Dismissed;
            state.BedPreConfirmed = true;
            if (ownership == "other-owner")
            {
                state.PhysicalControlCommandId = Guid.NewGuid();
            }
        }

        await SeedBedClearEvaluationAsync(db, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-15), null);
        db.ChangeTracker.Clear();
        PrintJobCompletionService service = CreateCompletionService(db);
        if (completion == "callback")
        {
            (await service.MarkCurrentJobAsCompletedAsync(id, "finished", new PrinterTerminalObservation(job.Name!))).Should().BeTrue();
        }
        else
        {
            (await service.SyncOrphanedPrintingJobsAsync(_ => null, QueueActorIdentity.Scheduler)).Should().Be(0);
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Printing);
            (await service.SyncOrphanedPrintingJobsAsync(
                printerId => FreshPrinterSnapshot(printerId, "Complete"), QueueActorIdentity.Scheduler)).Should().Be(1);
        }

        db.ChangeTracker.Clear();
        PrintJob requeued = await db.PrintJobs.SingleAsync(j => j.Id == job.Id);
        requeued.Status.Should().Be(PrintJobStatus.Queued);
        requeued.CompletedCopies.Should().Be(1);
        var dispatch = new AutoDispatchService(db, CreateHubContext(), NullLogger<AutoDispatchService>.Instance,
            statusReader: CompleteReader(id, DateTime.UtcNow.AddMinutes(-20)));
        (await dispatch.GetPrinterBedClearStatusAsync(id)).Confirmed.Should().BeFalse();
        PrinterDispatchState persisted = await db.PrinterDispatchStates.SingleAsync();
        persisted.LastBedClearInvalidationAtUtc.Should().NotBeNull();
        persisted.BedPreConfirmed.Should().BeFalse();
        persisted.AutoDispatchState.Should().Be(ownership == "missing" ? AutoDispatchState.None : AutoDispatchState.Dismissed);
        persisted.ActiveJobId.Should().Be(state.ActiveJobId);
        persisted.ActiveDispatchAttemptId.Should().Be(state.ActiveDispatchAttemptId);
        persisted.PhysicalControlCommandId.Should().Be(state.PhysicalControlCommandId);
        if (ownership == "other-owner")
        {
            (await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Printing);
            (await db.QueueDispatchAttempts.SingleAsync()).Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
        }
        else
        {
            await SeedBedClearEvaluationAsync(db, fixture, "operator-2", DateTime.UtcNow, null);
            (await dispatch.GetPrinterBedClearStatusAsync(id)).Confirmed.Should().BeTrue();
        }
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("abort")]
    [InlineData("copy")]
    [InlineData("dismissed")]
    [InlineData("job-edited")]
    [InlineData("dismissed-after-assignment")]
    [InlineData("claim-write-failure")]
    [Trait("Category", "DbHeavy")]
    public async Task AutoDispatch_SelectedReadyPlan_WaitingForCapacityRequiresOriginalApproval(string change)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedStandardJobAsync(db);
        Guid id = fixture.PrinterId;
        PrintJob job = await db.PrintJobs.SingleAsync();
        job.Status = PrintJobStatus.Queued;
        job.Copies = 2;
        (await db.Printers.SingleAsync()).AutoDispatchEnabled = true;
        (await db.PrinterDispatchStates.SingleAsync()).AutoDispatchState = AutoDispatchState.Ready;
        DispatchSettings settings = await EnableAutomaticDispatchAsync(db);
        settings.MaxConcurrentDispatches = 1;
        await db.SaveChangesAsync();

        string root = Path.Join(AppContext.BaseDirectory, $"auto-plan-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, "gcode"));
        try
        {
            string file = (await db.GcodeFiles.SingleAsync()).FileName;
            await File.WriteAllBytesAsync(Path.Join(root, "gcode", file), AuthoritativeGcodeBytes);
            var storage = new Mock<IStoragePathService>();
            storage.Setup(s => s.GetGcodeStorageDirectory()).Returns(root);
            var printers = new Mock<IPrintersService>();
            printers.Setup(p => p.UploadAndStartPrintAsync(id, It.IsAny<string>(), It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(UploadAndPrintResult.Ok("automatic"));
            var scorer = new Mock<IDispatchScorer>(MockBehavior.Strict);
            scorer.Setup(s => s.ScorePrinterForJobAsync(job.Id, id, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new DispatchScore(id, "printer", 100, [], false, []));
            var idle = DispatchTestDoubles.OnlineIdleReader(id);
            var selected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var coverage = new Mock<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageBroadcaster>();
            bool claimFailure = change == "claim-write-failure";
            (long Job, long State)? assignedRevisions = null;
            if (change == "dismissed-after-assignment" || claimFailure)
            {
                coverage.Setup(c => c.BroadcastPrinterChangedAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()))
                    .Returns(async () =>
                    {
                        await using AppDbContext other = CreateContext();
                        if (claimFailure)
                        {
                            assignedRevisions = (
                                await other.PrintJobs.Select(j => j.Revision).SingleAsync(),
                                await other.PrinterDispatchStates.Select(s => s.Revision).SingleAsync());
                            await other.Database.ExecuteSqlRawAsync("""
                                CREATE TRIGGER fail_claim BEFORE INSERT ON QueueDispatchOutbox
                                WHEN NEW.EventType = 'PrintFarmer.Queue.JobDispatchStarted.v1'
                                BEGIN SELECT RAISE(FAIL, 'Injected claim write failure'); END;
                                """);
                            return;
                        }

                        (await other.PrinterDispatchStates.SingleAsync()).AutoDispatchState = AutoDispatchState.Dismissed;
                        await other.SaveChangesAsync();
                    });
            }

            await using ServiceProvider services = new ServiceCollection()
                .AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString))
                .AddSingleton(scorer.Object)
                .AddScoped<IJobDispatchService>(sp =>
                {
                    AppDbContext workerDb = sp.GetRequiredService<AppDbContext>();
                    var management = CreateManagementService(workerDb, printers.Object, storage.Object, idle);
                    selected.SetResult();
                    return new JobDispatchService(scorer.Object, Mock.Of<IBedClearConfirmedDispatchScorer>(MockBehavior.Strict), management, Mock.Of<ISpoolmanService>(), workerDb,
                        NullLogger<JobDispatchService>.Instance,
                        coverage.Object,
                        Mock.Of<Farm.Infrastructure.Services.PartsInventory.IPartOutputSnapshotService>());
                })
                .BuildServiceProvider();
            using var concurrency = new DispatchConcurrencyCoordinator();
            IHubContext<PrinterHub> hub = CreateHubContext();
            using var worker = new AutoDispatchBackgroundService(new AutoDispatchTrigger(),
                services.GetRequiredService<IServiceScopeFactory>(), concurrency, hub,
                NullLogger<AutoDispatchBackgroundService>.Instance);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Task pending;
            using (await concurrency.AcquireCapacityAsync(1, timeout.Token))
            {
                pending = worker.ProcessPrinterIdleAsync(id, skipIdleThreshold: true, timeout.Token);
                await selected.Task.WaitAsync(timeout.Token);
                pending.IsCompleted.Should().BeFalse();
                if (change is "abort" or "copy")
                {
                    DispatchClaimService claims = CreateClaim(db, idle);
                    DispatchClaimResult claim = await claims.AcquireClaimAsync(
                        new DispatchClaimRequest(job.Id, id, "operator-1", "Manual", null, null, null));
                    claim.Success.Should().BeTrue(claim.ErrorDetail);
                    (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "manual", file)).Should().BeTrue();
                    db.ChangeTracker.Clear();
                    if (change == "abort")
                    {
                        printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                            .ReturnsAsync(BackendControlOutcome.Accepted());
                        var controller = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
                            controls: CreateOperatorControls(id, printers.Object, TimeProvider.System));
                        (await controller.AbortPrintAsync(job.Id)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
                    }
                    else
                    {
                        (await CreateCompletionService(db).MarkCurrentJobAsCompletedAsync(id, "finished",
                            new PrinterTerminalObservation(file, claim.Attempt.Id))).Should().BeTrue();
                    }
                }
                else if (change == "dismissed")
                {
                    (await db.PrinterDispatchStates.SingleAsync()).AutoDispatchState = AutoDispatchState.Dismissed;
                    await db.SaveChangesAsync();
                }
                else if (change == "job-edited")
                {
                    job.Priority = (int)PrintJobPriority.High;
                    await db.SaveChangesAsync();
                }

                (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Queued);
            }

            await pending.WaitAsync(timeout.Token);
            bool unchanged = change == "unchanged";
            printers.Verify(p => p.UploadAndStartPrintAsync(id, It.IsAny<string>(), It.IsAny<Stream>(),
                It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()), unchanged ? Times.Once : Times.Never);
            (await db.QueueDispatchAttempts.CountAsync()).Should().Be(change is "unchanged" or "abort" or "copy" ? 1 : 0);
            (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(unchanged ? PrintJobStatus.Printing : PrintJobStatus.Queued);
            (await db.DispatchLogs.CountAsync(l => l.Action == DispatchAction.Dispatched))
                .Should().Be(change is "unchanged" or "dismissed-after-assignment" or "claim-write-failure" ? 1 : 0);
            if (claimFailure)
            {
                assignedRevisions.Should().NotBeNull();
                (await db.PrintJobs.Select(j => j.Revision).SingleAsync()).Should().Be(assignedRevisions!.Value.Job);
                PrinterDispatchState state = await db.PrinterDispatchStates.AsNoTracking().SingleAsync();
                state.Revision.Should().Be(assignedRevisions.Value.State);
                state.ActiveDispatchAttemptId.Should().BeNull();
                state.AutoDispatchState.Should().Be(AutoDispatchState.Ready);
                (await db.QueueDispatchOutbox.AnyAsync()).Should().BeFalse();
                DispatchLog failure = await db.DispatchLogs.SingleAsync(l => l.Action == DispatchAction.Failed);
                failure.Reason.Should().Contain("Check the queue and printer status").And.NotContain("ETag");
                Mock.Get(hub.Clients.Group("test")).Verify(c => c.SendCoreAsync(
                    "dispatchfailed", It.Is<object?[]>(args => args[0] is DispatchFailedEvent &&
                        failure.Reason == "Auto-dispatch failed: " + ((DispatchFailedEvent)args[0]!).Reason),
                    It.IsAny<CancellationToken>()), Times.Once);
            }

            (await db.DispatchLogs.CountAsync(l => l.Action == DispatchAction.Failed)).Should().Be(claimFailure ? 1 : 0);
            Mock.Get(hub.Clients.Group("test")).Verify(c => c.SendCoreAsync(
                "dispatchfailed", It.IsAny<object?[]>(), It.IsAny<CancellationToken>()), claimFailure ? Times.Once : Times.Never);
            if (unchanged)
            {
                (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).ActorSubject.Should().Be("system:auto-dispatch");
                (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).AutoDispatchState.Should().Be(AutoDispatchState.None);
            }
            else if (change == "dismissed-after-assignment")
            {
                (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).AutoDispatchState.Should().Be(AutoDispatchState.Dismissed);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<DispatchSettings> EnableAutomaticDispatchAsync(AppDbContext db)
    {
        DispatchSettings? settings = await db.DispatchSettings.SingleOrDefaultAsync();
        settings ??= db.DispatchSettings.Add(new DispatchSettings()).Entity;
        settings.AutoDispatchEnabled = true;
        settings.AutoDispatchMode = AutoDispatchMode.Auto;
        return settings;
    }

    private async Task AssertStartupIntentAsync(AppDbContext db, Guid id, bool expected)
    {
        await EnableAutomaticDispatchAsync(db);
        await db.SaveChangesAsync();
        await using ServiceProvider services = new ServiceCollection()
            .AddDbContext<AppDbContext>(o => o.UseSqlite(_connectionString))
            .BuildServiceProvider();
        var trigger = new AutoDispatchTrigger();
        using var concurrency = new DispatchConcurrencyCoordinator();
        using var worker = new AutoDispatchBackgroundService(trigger, services.GetRequiredService<IServiceScopeFactory>(),
            concurrency, CreateHubContext(), NullLogger<AutoDispatchBackgroundService>.Instance);
        await worker.ReconcileStartupEligiblePrintersAsync(default);
        trigger.IntentStateCount.Should().Be(expected ? 1 : 0);
        if (expected)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            (await trigger.ReadAsync(timeout.Token)).PrinterId.Should().Be(id);
        }
        else
        {
            PrinterDispatchState state = await db.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == id);
            state.BedPreConfirmed.Should().BeFalse();
            state.AutoDispatchState.Should().NotBe(AutoDispatchState.Ready);
        }
    }

    private static async Task AssertNeedsFreshClearanceAsync(AppDbContext db, Fixture fixture, IPrinterStatusSnapshotReader reader)
    {
        Guid id = fixture.PrinterId;
        var dispatch = new AutoDispatchService(db, CreateHubContext(), NullLogger<AutoDispatchService>.Instance, statusReader: reader);
        (await dispatch.GetStatusAsync(id)).State.Should().Be(nameof(AutoDispatchState.PendingReady));
        (await dispatch.GetAllStatusAsync()).Printers.Single().State.Should().Be(nameof(AutoDispatchState.PendingReady));
        (await dispatch.GetPrinterBedClearStatusAsync(id)).Confirmed.Should().BeFalse();
        var request = new DispatchClaimRequest(fixture.JobId, id, "operator-1", "Manual", null, null, null);
        DispatchClaimService claims = CreateClaim(db, reader);
        (await claims.AcquireClaimAsync(request)).ErrorCode.Should().Be("printer_busy_telemetry");
        (await db.QueueDispatchAttempts.CountAsync()).Should().Be(1);
        await SeedBedClearEvaluationAsync(db, fixture, "operator-1", DateTime.UtcNow, null);
        (await dispatch.GetPrinterBedClearStatusAsync(id)).Confirmed.Should().BeTrue();
        DispatchClaimResult next = await claims.AcquireClaimAsync(request);
        next.Success.Should().BeTrue(next.ErrorDetail);
        next.Attempt!.PrintJobId.Should().Be(fixture.JobId);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_AbortedPrintBetweenPolls_RequiresFreshClearanceBeforeNextClaim(bool anotherJob, bool lateSample)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false);
        Guid id = fixture.PrinterId;
        Printer printer = await db.Printers.SingleAsync();
        printer.AutoDispatchEnabled = true;
        Printer unaffected = BuildPrinter(printer.ManufacturerId, printer.ModelId);
        unaffected.Name = "Other printer";
        db.Printers.Add(unaffected);
        (await db.PrintJobs.SingleAsync()).Status = PrintJobStatus.Queued;
        IPrinterStatusSnapshotReader reader = CompleteReader(id, DateTime.UtcNow.AddMinutes(-5));
        await SeedBedClearEvaluationAsync(db, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), null);
        await SeedBedClearEvaluationAsync(db, fixture with { PrinterId = unaffected.Id }, "operator-1", DateTime.UtcNow.AddMinutes(-1), null);
        var ready = new AutoDispatchService(db, CreateHubContext(), NullLogger<AutoDispatchService>.Instance);
        (await ready.MarkPreClearAsync(id, "operator-1")).BedPreConfirmed.Should().BeTrue();
        await AssertStartupIntentAsync(db, id, expected: true);
        var request = new DispatchClaimRequest(fixture.JobId, id, "operator-1", "Manual", null, null, null);
        DispatchClaimService claims = CreateClaim(db, reader);
        DispatchClaimResult claim = await claims.AcquireClaimAsync(request);
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "short-print")).Should().BeTrue();

        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(id, printers.Object, TimeProvider.System));
        (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(200);
        db.ChangeTracker.Clear();
        await AssertAbortedOnceAsync(db, fixture.JobId, claim.Attempt.Id);
        await AssertStartupIntentAsync(db, id, expected: false);
        var otherDispatch = new AutoDispatchService(db, CreateHubContext(), NullLogger<AutoDispatchService>.Instance,
            statusReader: CompleteReader(unaffected.Id, DateTime.UtcNow.AddMinutes(-5)));
        (await otherDispatch.GetPrinterBedClearStatusAsync(unaffected.Id)).Confirmed.Should().BeTrue();

        if (lateSample)
        {
            // An acknowledgement's camera sample can be persisted after the command ran.
            await SeedBedClearEvaluationAsync(db, fixture, "operator-2", DateTime.UtcNow.AddSeconds(-30), null);
        }

        if (anotherJob)
        {
            // Load the dependants so EF applies the production cascade even with fixture FKs off.
            db.PrintJobs.Remove(await db.PrintJobs.Include(j => j.StateHistory).SingleAsync(j => j.Id == fixture.JobId));
            var other = new PrintJob
            {
                Id = Guid.NewGuid(),
                AssignedPrinterId = id,
                QueuePosition = 2,
                GcodeFileId = fixture.GcodeId,
                Status = PrintJobStatus.Queued,
            };
            db.PrintJobs.Add(other);
            await db.SaveChangesAsync();
            (await db.JobStateHistories.AnyAsync(h => h.RetiredPrinterId == id)).Should().BeFalse();
            request = new DispatchClaimRequest(other.Id, id, "operator-1", "Manual", null, null, null);
        }

        var dispatch = new AutoDispatchService(db, CreateHubContext(), NullLogger<AutoDispatchService>.Instance, statusReader: reader);
        (await dispatch.GetStatusAsync(id)).State.Should().Be(nameof(AutoDispatchState.PendingReady));
        (await dispatch.GetPrinterBedClearStatusAsync(id)).Confirmed.Should().BeFalse();
        (await claims.AcquireClaimAsync(request)).ErrorCode.Should().Be("printer_busy_telemetry");
        (await db.QueueDispatchAttempts.CountAsync()).Should().Be(1);
        await SeedBedClearEvaluationAsync(db, fixture, "operator-1", DateTime.UtcNow, null);
        (await dispatch.GetStatusAsync(id)).State.Should().Be(nameof(AutoDispatchState.None));
        (await dispatch.GetPrinterBedClearStatusAsync(id)).Confirmed.Should().BeTrue();
        DispatchClaimResult next = await claims.AcquireClaimAsync(request);
        next.Success.Should().BeTrue(next.ErrorDetail);
        next.Attempt!.PrintJobId.Should().Be(request.JobId);
        printers.Verify(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_WithoutConfirmation_RejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
        result.ObservedPrinterState.Should().Be("Complete", "the queue page prompts for bed-clear from this field");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_ControllerDispatch_ReturnsTypedBusyDenial()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        byte[] rowVersion = (await seed.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).RowVersion!;

        await using AppDbContext ctx = CreateContext();
        var printers = new Mock<IPrintersService>();
        PrintJobManagementService management = CreateManagementService(ctx, printers.Object,
            statusReader: CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)));
        JobQueueController controller = CreateJobQueueController(management,
            Mock.Of<IBedClearAcknowledgementService>(), ctx);
        controller.Request.Headers.IfMatch = $"\"{Convert.ToBase64String(rowVersion)}\"";

        IActionResult response = await controller.DispatchJobAsync(fixture.JobId);

        BadRequestObjectResult badRequest = Assert.IsType<BadRequestObjectResult>(response);
        JsonElement body = JsonSerializer.SerializeToElement(badRequest.Value,
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        body.GetProperty("errorCode").GetString().Should().Be("printer_busy_telemetry");
        body.GetProperty("observedPrinterState").GetString().Should().Be("Complete",
            "the queue page opens the bed-clear dialog from this response field");
        body.GetProperty("detail").GetString().Should().NotBeNullOrWhiteSpace();
        body.GetProperty("error").GetString().Should().StartWith("printer_busy_telemetry");
        printers.Verify(x => x.UploadAndStartPrintAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<Stream>(),
            It.IsAny<IProgress<UploadAndPrintStage>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_NewerPrintFinishedAfterConfirmation_RejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid olderPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-30));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-20), olderPrint);
        await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-2));

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-25)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse("a confirmation recorded before a newer print finished cannot clear its bed");
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_ConfirmationBeforeCurrentTelemetryEpoch_RejectsAsBusy()
    {
        // The Complete epoch restarts after any offline period, stale gap, or state/file change,
        // so a confirmation recorded before the restart no longer describes the bed.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-30));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-20), previousPrint);

        var logger = new BedClearClaimLogger();
        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                ctx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)),
                logger: logger)
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
        await using AppDbContext verify = CreateContext();
        QueueOperationAudit denial = await verify.QueueOperationAudits
            .SingleAsync(audit => audit.PrintJobId == fixture.JobId && audit.Outcome == QueueAuditOutcomes.Denied);
        denial.ReasonCode.Should().Be("printer_busy_telemetry", "the denial code clients rely on is unchanged");
        using System.Text.Json.JsonDocument detail = System.Text.Json.JsonDocument.Parse(denial.DetailJson!);
        detail.RootElement.GetProperty("bedClearRejectionReason").GetString()
            .Should().Be(BedClearRejectionReasons.EpochReset);
        IReadOnlyDictionary<string, object?> fields = logger.Rejections.Single();
        fields["BedClearRejectionReason"].Should().Be(BedClearRejectionReasons.EpochReset);
        fields["PrinterId"].Should().Be(fixture.PrinterId);
        fields["JobId"].Should().Be(fixture.JobId);
        fields["DiagnosticContext"].Should().Be(BedClearConfirmationDiagnostics.DispatchClaimContext);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_DiagnosisFailure_KeepsBusyDenialAndAuditsFailure()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-30));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-20), previousPrint);
        var logger = new BedClearClaimLogger { ThrowOnRejection = true };

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                ctx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)),
                logger: logger)
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry", "a diagnostics failure never changes the claim outcome");
        logger.DiagnosisFailures.Should().Be(1);
        await using AppDbContext verify = CreateContext();
        QueueOperationAudit denial = await verify.QueueOperationAudits
            .SingleAsync(audit => audit.PrintJobId == fixture.JobId && audit.Outcome == QueueAuditOutcomes.Denied);
        denial.ReasonCode.Should().Be("printer_busy_telemetry");
        using System.Text.Json.JsonDocument detail = System.Text.Json.JsonDocument.Parse(denial.DetailJson!);
        detail.RootElement.GetProperty("bedClearRejectionReason").GetString()
            .Should().Be(BedClearRejectionReasons.DiagnosisFailed);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_WithoutTelemetryEpoch_RejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), previousPrint);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId, "Complete"))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse("an unknown telemetry epoch cannot prove the confirmation is still current");
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(QueueActorIdentity.AutoDispatch, true)]
    [InlineData("system:recovery", true)]
    [InlineData("operator-1", false)]
    public async Task CompleteTelemetry_SystemOrUnflaggedConfirmation_RejectsAsBusy(
        string confirmingActor,
        bool confirmsPrinterBedClear)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(
            seed,
            fixture,
            confirmingActor,
            DateTime.UtcNow.AddMinutes(-1),
            previousPrint,
            confirmsPrinterBedClear);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("Error")]
    [InlineData("Attention")]
    [InlineData("Paused")]
    [InlineData("Printing")]
    [InlineData("Busy")]
    public async Task NonIdleTelemetry_WithValidConfirmation_StillRejectsAsBusy(string state)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), previousPrint);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                ctx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9), state: state))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_StaleOrOffline_StillRejectedWithConfirmation()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddHours(-4));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddHours(-3), previousPrint);
        var request = new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", null, null, null);

        await using AppDbContext staleCtx = CreateContext();
        DispatchClaimResult stale = await CreateClaim(
                staleCtx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddHours(-3.5), ageSeconds: 7200))
            .AcquireClaimAsync(request);
        stale.ErrorCode.Should().Be("telemetry_stale");

        await using AppDbContext offlineCtx = CreateContext();
        DispatchClaimResult offline = await CreateClaim(
                offlineCtx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddHours(-3.5), online: false))
            .AcquireClaimAsync(request);
        offline.ErrorCode.Should().Be("printer_offline");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AdHoc_CompleteTelemetry_RejectsAsBusyEvenWithConfirmation()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-1", DateTime.UtcNow.AddMinutes(-1), previousPrint);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "operator-1", "SliceBridge", "file.gcode"));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_WithJobAcknowledgementInCurrentEpoch_Claims()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeTrue(result.ErrorDetail);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_WithJobAcknowledgement_WrongKey_RejectsAsBusy()
    {
        // A failed acknowledgement fence on a finished print keeps the existing busy response.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", "other-ack-key", null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_WithExpiredJobAcknowledgement_RejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        PrinterDispatchState state = await seed.PrinterDispatchStates
            .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
        state.AcknowledgementExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        await seed.SaveChangesAsync();

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_JobAcknowledgementBeforeCurrentEpoch_RejectsAsBusy()
    {
        // A Complete epoch that restarted after the acknowledgement (a newer finish, an offline
        // gap, or a state change) means the acknowledgement no longer describes the bed.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        PrinterDispatchState state = await seed.PrinterDispatchStates
            .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
        state.AcknowledgedAtUtc = DateTime.UtcNow.AddMinutes(-10);
        await seed.SaveChangesAsync();

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_FutureTelemetryEpoch_WithJobAcknowledgement_RejectsAsBusy()
    {
        // Mirrors CompleteTelemetry_WithJobAcknowledgementInCurrentEpoch_Claims; only the telemetry
        // epoch moves into the future. A clock-skewed epoch must not admit the acknowledgement.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
        await AssertPostPrintDenialPreservesAcknowledgementAsync(fixture);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_FutureJobAcknowledgement_RejectsAsBusy()
    {
        // Mirrors CompleteTelemetry_WithJobAcknowledgementInCurrentEpoch_Claims; only the
        // acknowledgement timestamp moves into the future, so it still follows the past epoch.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        PrinterDispatchState state = await seed.PrinterDispatchStates
            .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
        state.AcknowledgedAtUtc = DateTime.UtcNow.AddMinutes(5);
        await seed.SaveChangesAsync();

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
        await AssertPostPrintDenialPreservesAcknowledgementAsync(fixture);
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("wrong-key")]
    [InlineData("expired")]
    public async Task CompleteTelemetry_CalibrationJob_InvalidAcknowledgementAndCompatibilityFailure_RejectsAsBusy(
        string acknowledgementDefect)
    {
        // Both the acknowledgement fence and calibration compatibility fail. The post-print busy
        // response must take precedence over the compatibility error, so a finished print is never
        // reported as a job-definition defect.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(
            seed, withAck: true, jobKind: JobKind.FilamentCalibration);
        Printer target = await seed.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        target.FirmwareFamily = PrinterFirmwareFamily.Other;
        if (acknowledgementDefect == "expired")
        {
            PrinterDispatchState state = await seed.PrinterDispatchStates
                .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
            state.AcknowledgementExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
        }

        await seed.SaveChangesAsync();
        Printer printer = await seed.Printers.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrintJob reloaded = await seed.PrintJobs.AsNoTracking()
            .SingleAsync(candidate => candidate.Id == fixture.JobId);
        DispatchSafetyGates.EvaluateCalibrationCompatibility(reloaded, printer)?.ErrorCode
            .Should().Be("firmware_family_mismatch", "the compatibility failure must be real");

        string requestKey = acknowledgementDefect == "wrong-key" ? "other-ack-key" : fixture.AckKey;
        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", requestKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
        await AssertPostPrintDenialPreservesAcknowledgementAsync(fixture);
    }

    private async Task AssertPostPrintDenialPreservesAcknowledgementAsync(Fixture fixture)
    {
        await using AppDbContext verify = CreateContext();
        QueueOperationAudit denial = await verify.QueueOperationAudits
            .SingleAsync(audit => audit.PrintJobId == fixture.JobId && audit.Outcome == QueueAuditOutcomes.Denied);
        denial.ReasonCode.Should().Be("printer_busy_telemetry");
        using (System.Text.Json.JsonDocument detail = System.Text.Json.JsonDocument.Parse(denial.DetailJson!))
        {
            detail.RootElement.GetProperty("bedClearRejectionReason").GetString()
                .Should().NotBeNullOrEmpty("a post-print busy denial records why the printer-level confirmation was not used");
        }

        PrinterDispatchState dispatchState = await verify.PrinterDispatchStates
            .SingleAsync(state => state.PrinterId == fixture.PrinterId);
        dispatchState.AcknowledgedJobId.Should().Be(
            fixture.JobId,
            "a busy rejection must not consume the acknowledgement");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task CompleteTelemetry_SystemActorJobAcknowledgement_RejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        PrinterDispatchState state = await seed.PrinterDispatchStates
            .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId);
        state.AcknowledgedBySubject = QueueActorIdentity.AutoDispatch;
        await seed.SaveChangesAsync();

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5)))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RawStoppedTelemetry_WithJobAcknowledgement_RejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                ctx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5), rawActivityState: "STOPPED"))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse("a stopped print is not a confirmed finished print");
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task PrintingTelemetry_WithJobAcknowledgement_StillRejectsAsBusy()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(
                ctx,
                CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5), state: "Printing"))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("printer_busy_telemetry");
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData("Complete", null, "operator-1", BedClearAckOutcome.Accepted)]
    [InlineData("Complete", "FINISHED", "operator-1", BedClearAckOutcome.Accepted)]
    [InlineData("Complete", "STOPPED", "operator-1", BedClearAckOutcome.PrinterBusy)]
    [InlineData("Complete", null, QueueActorIdentity.AutoDispatch, BedClearAckOutcome.PrinterBusy)]
    [InlineData("Complete", null, "system:recovery", BedClearAckOutcome.PrinterBusy)]
    [InlineData("Printing", null, "operator-1", BedClearAckOutcome.PrinterBusy)]
    [InlineData("Paused", null, "operator-1", BedClearAckOutcome.PrinterBusy)]
    public async Task BedClearAcknowledgement_PostPrintTelemetry_AcceptsOnlyOperatorFinishedPrint(
        string state,
        string? rawActivityState,
        string actorSubject,
        BedClearAckOutcome expected)
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        PrintJob job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState dispatchState = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5), state: state, rawActivityState: rawActivityState),
            NullLogger<BedClearAcknowledgementService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                actorSubject,
                "post-print-ack",
                dispatchState.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(expected, result.ErrorDetail);
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BedClearAcknowledgement_ExistingPrinterConfirmation_LogsRedundantPromptOnly(bool priorConfirmation)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        if (priorConfirmation)
        {
            await SeedBedClearEvaluationAsync(seed, fixture, "operator-2", DateTime.UtcNow.AddMinutes(-1), previousPrint);
        }

        await using AppDbContext context = CreateContext();
        PrintJob job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState dispatchState = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        Guid? existingConfirmationId = priorConfirmation
            ? (await context.BedClearEvaluations.SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId)).Id
            : null;
        var logger = new StructuredLogCapture<BedClearAcknowledgementService>();
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)),
            logger,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "post-print-ack",
                dispatchState.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(BedClearAckOutcome.Accepted, result.ErrorDetail);
        IReadOnlyDictionary<string, object?>[] redundant = logger.Entries
            .Where(entry => entry.Message.StartsWith("BedClearRedundantPrompt ", StringComparison.Ordinal))
            .Select(entry => entry.Fields)
            .ToArray();
        if (!priorConfirmation)
        {
            redundant.Should().BeEmpty();
            return;
        }

        IReadOnlyDictionary<string, object?> fields = redundant.Should().ContainSingle().Subject;
        fields["BedClearPromptReason"].Should().Be(BedClearConfirmationDiagnostics.RedundantPromptReason);
        fields["DiagnosticContext"].Should().Be(BedClearConfirmationDiagnostics.AcknowledgeContext);
        fields["PrinterId"].Should().Be(fixture.PrinterId);
        fields["JobId"].Should().Be(fixture.JobId);
        fields["PrinterName"].Should().Be(printer.Name);
        fields["PrinterBackend"].Should().Be((PrinterBackend)printer.Backend);
        fields.Should().ContainKey("PrinterModel");
        fields["ConfirmationId"].Should().Be(existingConfirmationId);
        fields["ConfirmedAfterPrintJobId"].Should().Be(previousPrint);
        fields["ConfirmationSource"].Should().Be(BedClearConfirmationDiagnostics.MarkBedClearSource);
        fields["ConfirmationActorSubject"].Should().Be("operator-2");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_RedundantPromptCheckFails_StillAccepts()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-2", DateTime.UtcNow.AddMinutes(-1), previousPrint);

        var failing = new FailFirstConfirmationLookupInterceptor();
        await using AppDbContext context = CreateContext(failing);
        PrintJob job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState dispatchState = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        var logger = new StructuredLogCapture<BedClearAcknowledgementService>();
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)),
            logger,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "post-print-ack",
                dispatchState.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(BedClearAckOutcome.Accepted, result.ErrorDetail);
        failing.Failures.Should().Be(1);
        logger.Entries.Should().ContainSingle(entry =>
            entry.Message.StartsWith("BedClearRedundantPrompt check failed", StringComparison.Ordinal));
        logger.Entries.Should().NotContain(entry =>
            entry.Message.StartsWith("BedClearRedundantPrompt ", StringComparison.Ordinal) &&
            !entry.Message.StartsWith("BedClearRedundantPrompt check failed", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_CancelledAfterCommit_StillLogsRedundantPrompt()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);
        Guid previousPrint = await SeedTerminalPrintAsync(seed, fixture, DateTime.UtcNow.AddMinutes(-10));
        await SeedBedClearEvaluationAsync(seed, fixture, "operator-2", DateTime.UtcNow.AddMinutes(-1), previousPrint);

        using var cancellation = new CancellationTokenSource();
        await using AppDbContext context = CreateContext(new CancelOnCommitInterceptor(cancellation));
        PrintJob job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState dispatchState = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        var logger = new StructuredLogCapture<BedClearAcknowledgementService>();
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-9)),
            logger,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        // The client disconnects as the acknowledgement commits. Later shadow-evidence steps
        // already observed cancellation before this change; the diagnostic must still be written.
        await FluentActions.Invoking(() => acknowledgement.AcknowledgeAsync(
                new AcknowledgeBedClearRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator-1",
                    "post-print-ack",
                    dispatchState.RowVersion,
                    printer.ConfigurationRevision,
                    job.RowVersion),
                cancellation.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        cancellation.IsCancellationRequested.Should().BeTrue();
        await using AppDbContext verify = CreateContext();
        (await verify.PrinterDispatchStates.AsNoTracking()
                .SingleAsync(candidate => candidate.PrinterId == fixture.PrinterId))
            .AcknowledgedJobId.Should().Be(fixture.JobId);
        logger.Entries
            .Count(entry => entry.Message.StartsWith("BedClearRedundantPrompt ", StringComparison.Ordinal))
            .Should().Be(1);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_PostPrintEpochChangesDuringValidation_RejectsAsBusy()
    {
        // Another print ran and finished while the acknowledgement was being validated: the
        // operator's confirmation describes the previous finished print, so it must not persist.
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        PrintJob job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState dispatchState = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        PrinterStatusSnapshot? observed = CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddMinutes(-5))
            .GetStatusSnapshot(fixture.PrinterId);
        PrinterStatusSnapshot? newerFinish = CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddSeconds(-1))
            .GetStatusSnapshot(fixture.PrinterId);
        var reader = new Mock<IPrinterStatusSnapshotReader>();
        reader.SetupSequence(candidate => candidate.GetStatusSnapshot(fixture.PrinterId))
            .Returns(observed)
            .Returns(newerFinish);
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            reader.Object,
            NullLogger<BedClearAcknowledgementService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "post-print-ack",
                dispatchState.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(BedClearAckOutcome.PrinterBusy, result.ErrorDetail);
        reader.Verify(candidate => candidate.GetStatusSnapshot(fixture.PrinterId), Times.Exactly(2));
        PrinterDispatchState persisted = await context.PrinterDispatchStates.AsNoTracking().SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        persisted.AcknowledgedJobId.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_IdleBecomesCompleteDuringValidation_RejectsAsBusy()
    {
        // The operator confirmed an idle bed, but a print ran and finished during validation:
        // the confirmation must not transfer into the newly occupied bed's Complete epoch.
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        PrintJob job = await context.PrintJobs.SingleAsync(candidate => candidate.Id == fixture.JobId);
        Printer printer = await context.Printers.SingleAsync(candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState dispatchState = await context.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        PrinterStatusSnapshot? observedIdle = DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId)
            .GetStatusSnapshot(fixture.PrinterId);
        PrinterStatusSnapshot? newerFinish = CompleteReader(fixture.PrinterId, DateTime.UtcNow.AddSeconds(-1))
            .GetStatusSnapshot(fixture.PrinterId);
        var reader = new Mock<IPrinterStatusSnapshotReader>();
        reader.SetupSequence(candidate => candidate.GetStatusSnapshot(fixture.PrinterId))
            .Returns(observedIdle)
            .Returns(newerFinish);
        var acknowledgement = new BedClearAcknowledgementService(
            context,
            new DbOutboxSequenceAllocator(),
            reader.Object,
            NullLogger<BedClearAcknowledgementService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

        AcknowledgeBedClearResult result = await acknowledgement.AcknowledgeAsync(
            new AcknowledgeBedClearRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "idle-ack",
                dispatchState.RowVersion,
                printer.ConfigurationRevision,
                job.RowVersion));

        result.Outcome.Should().Be(BedClearAckOutcome.PrinterBusy, result.ErrorDetail);
        reader.Verify(candidate => candidate.GetStatusSnapshot(fixture.PrinterId), Times.Exactly(2));
        PrinterDispatchState persisted = await context.PrinterDispatchStates.AsNoTracking().SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        persisted.AcknowledgedJobId.Should().BeNull();
    }


    // =========================================================================
    // Ad-hoc telemetry gate: fail-closed
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AdHoc_MissingTelemetry_FailsClosed()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);

        await using AppDbContext ctx = CreateContext();
        // NoTelemetryReader simulates a printer that has never reported status.
        DispatchClaimResult result = await CreateClaim(ctx, DispatchTestDoubles.NoTelemetryReader())
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "SliceBridge", "file.gcode"));

        result.Success.Should().BeFalse("ad-hoc dispatch must fail closed when no telemetry is available");
        result.ErrorCode.Should().Be("telemetry_unavailable");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AdHoc_StaleTelemetry_FailsClosed()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: false);

        await using AppDbContext ctx = CreateContext();
        DispatchClaimResult result = await CreateClaim(ctx, DispatchTestDoubles.StaleReader(fixture.PrinterId))
            .AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(fixture.PrinterId, "op", "SliceBridge", "file.gcode"));

        result.Success.Should().BeFalse("ad-hoc dispatch must fail closed when telemetry is stale");
        result.ErrorCode.Should().Be("telemetry_stale");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AdvertisedTelemetrySla_IsIdenticalForClaimAndBedClearAcknowledgement()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        IPrinterStatusSnapshotReader twentySecondOld =
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId, ageSeconds: 20);
        IPrinterTelemetryFreshnessPolicy tenSecondSla =
            DispatchTestDoubles.TelemetryFreshnessPolicy(
                TimeSpan.FromSeconds(10));

        await using AppDbContext claimContext = CreateContext();
        DispatchClaimResult claim = await CreateClaim(
                claimContext,
                twentySecondOld,
                tenSecondSla)
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator",
                "Manual",
                fixture.AckKey,
                null,
                null));

        claim.Success.Should().BeFalse();
        claim.ErrorCode.Should().Be("telemetry_stale");

        await using AppDbContext acknowledgementContext = CreateContext();
        PrintJob job = await acknowledgementContext.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        Printer printer = await acknowledgementContext.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        PrinterDispatchState state =
            await acknowledgementContext.PrinterDispatchStates.SingleAsync(
                candidate => candidate.PrinterId == fixture.PrinterId);
        state.AcknowledgedJobId = null;
        state.AcknowledgedAtUtc = null;
        state.AcknowledgedBySubject = null;
        state.AcknowledgementIdempotencyKey = null;
        state.AcknowledgementExpiresAtUtc = null;
        state.AcknowledgedJobRowVersion = null;
        state.AcknowledgedQueueRevision = null;
        state.AcknowledgedPrinterConfigRevision = null;
        var acknowledgement = new BedClearAcknowledgementService(
            acknowledgementContext,
            new DbOutboxSequenceAllocator(),
            twentySecondOld,
            NullLogger<BedClearAcknowledgementService>.Instance,
            tenSecondSla,
            DispatchTestDoubles.ValidByteIntegrityVerifier());
        AcknowledgeBedClearResult acknowledged =
            await acknowledgement.AcknowledgeAsync(
                new AcknowledgeBedClearRequest(
                    fixture.JobId,
                    fixture.PrinterId,
                    "operator",
                    "sla-boundary",
                    state.RowVersion,
                    printer.ConfigurationRevision,
                    job.RowVersion));

        acknowledged.Outcome.Should().Be(
            BedClearAckOutcome.PrinterOfflineOrStale);
        acknowledged.ErrorDetail.Should().Contain("10 seconds");
    }

    // =========================================================================
    // Shared ordering selector
    // =========================================================================

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ReadyHead_UsesUrgentFirstOrdering()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationArtifactOnlyAsync(seed);

        await using AppDbContext ctx = CreateContext();
        Guid urgentId = Guid.NewGuid();
        foreach ((Guid id, PrintJobPriority priority, int position) in new[]
        {
            (Guid.NewGuid(), PrintJobPriority.Low, 1),
            (urgentId, PrintJobPriority.Urgent, 2),
            (Guid.NewGuid(), PrintJobPriority.Normal, 3),
        })
        {
            ctx.PrintJobs.Add(new PrintJob
            {
                Id = id,
                Name = priority.ToString(),
                GcodeFileId = fixture.GcodeId,
                AssignedPrinterId = fixture.PrinterId,
                Status = PrintJobStatus.Queued,
                Priority = (int)priority,
                QueuePosition = position,
                JobKind = JobKind.Standard,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                QueuedAt = DateTime.UtcNow,
            });
        }

        await ctx.SaveChangesAsync();

        await using AppDbContext verify = CreateContext();
        PrintJob head = await verify.PrintJobs
            .Where(j => j.AssignedPrinterId == fixture.PrinterId && j.Status == PrintJobStatus.Queued)
            .OrderByPriorityDescending()
            .FirstAsync();

        head.Id.Should().Be(urgentId, "Urgent must run first — an ascending sort would pick Low");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task AbortUpgrade_PopulatedSqlite_PinsOnlyActiveAcceptedOwners()
    {
        await using AppDbContext db = CreateContext();
        await AssertPopulatedAbortUpgradeAsync(db);
    }

    [Theory]
    [InlineData("PFARM_TEST_POSTGRES_CONN")]
    [InlineData("PFARM_TEST_SQLSERVER_CONN")]
    [Trait("Category", "Docker")]
    public async Task AbortUpgrade_PopulatedServer_PinsOnlyActiveAcceptedOwners(string variable)
    {
        await using var db = new AppDbContext(IsolatedServerOptions(variable));
        try
        {
            await AssertPopulatedAbortUpgradeAsync(db);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    private static DbContextOptions<AppDbContext> IsolatedServerOptions(string variable)
    {
        string? configured = Environment.GetEnvironmentVariable(variable);
        Assert.False(string.IsNullOrWhiteSpace(configured), $"Set {variable} for isolated Abort verification.");
        string name = $"pfarm_abort_{Guid.NewGuid():N}";
        var options = new DbContextOptionsBuilder<AppDbContext>();
        if (variable == "PFARM_TEST_POSTGRES_CONN")
        {
            var connection = new NpgsqlConnectionStringBuilder(configured) { Database = name, Pooling = false };
            options.UseNpgsql(connection.ConnectionString, sql => sql.MigrationsAssembly("Farm.Migrations.PostgreSQL"));
        }
        else
        {
            var connection = new SqlConnectionStringBuilder(configured) { InitialCatalog = name, Pooling = false };
            options.UseSqlServer(connection.ConnectionString, sql => sql.MigrationsAssembly("Farm.Migrations.SqlServer"));
        }

        return options.Options;
    }

    [Theory]
    [InlineData("PFARM_TEST_POSTGRES_CONN", false)]
    [InlineData("PFARM_TEST_POSTGRES_CONN", true)]
    [InlineData("PFARM_TEST_SQLSERVER_CONN", false)]
    [InlineData("PFARM_TEST_SQLSERVER_CONN", true)]
    [Trait("Category", "Docker")]
    public async Task HistoryRerun_ConcurrentTerminalWriter_BothCommit(string variable, bool abort)
    {
        var options = IsolatedServerOptions(variable);
        await using var db = new AppDbContext(options);
        try
        {
            await AssertHistoryRerunAndTerminalAsync(db, options, abort);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task HistoryRerun_SerialTerminalWriter_FencesPrinterBeforeCopy(bool abort)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString, sql => sql.MigrationsAssembly("Farm.Migrations.Sqlite")).Options;
        await using var db = new AppDbContext(options);
        await AssertHistoryRerunAndTerminalAsync(db, options, abort);
    }

    public enum RerunOrder
    {
        TerminalFirst,
        SlowVerification,
        BusyPrinter,
        IntentWinner,
    }

    [Theory]
    [Trait("Category", "Docker")]
    [InlineData("PFARM_TEST_POSTGRES_CONN", RerunOrder.SlowVerification)]
    [InlineData("PFARM_TEST_SQLSERVER_CONN", RerunOrder.SlowVerification)]
    [InlineData("PFARM_TEST_POSTGRES_CONN", RerunOrder.BusyPrinter)]
    [InlineData("PFARM_TEST_SQLSERVER_CONN", RerunOrder.BusyPrinter)]
    [InlineData("PFARM_TEST_POSTGRES_CONN", RerunOrder.IntentWinner)]
    [InlineData("PFARM_TEST_SQLSERVER_CONN", RerunOrder.IntentWinner)]
    public async Task HistoryRerun_ContendedPrinter_PreservesAbortAndIntent(string variable, RerunOrder order)
    {
        var options = IsolatedServerOptions(variable);
        await using var db = new AppDbContext(options);
        try
        {
            await AssertHistoryRerunAndTerminalAsync(db, options, true, order);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Theory]
    [Trait("Category", "DbHeavy")]
    [InlineData(RerunOrder.BusyPrinter)]
    [InlineData(RerunOrder.IntentWinner)]
    public async Task HistoryRerun_InjectedLockRefusal_UnwindsBeforeRetry(RerunOrder order)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite(_connectionString, sql => sql.MigrationsAssembly("Farm.Migrations.Sqlite")).Options;
        await using var db = new AppDbContext(options);
        await AssertHistoryRerunAndTerminalAsync(db, options, true, order);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task BedClearAcknowledgement_OnlyEnabledStateWriterLocksPrinterBeforeSequence(bool automatic)
    {
        await using var seed = CreateContext();
        Fixture fixture = await SeedStandardJobAsync(seed);
        var printer = await seed.Printers.SingleAsync(p => p.Id == fixture.PrinterId);
        printer.AutoDispatchEnabled = true;
        await seed.SaveChangesAsync();
        var job = await seed.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        var state = await seed.PrinterDispatchStates.SingleAsync(s => s.PrinterId == fixture.PrinterId);
        var fence = new PrinterWriteFence();
        await using var db = CreateContext(fence);
        var allocator = new Mock<IDbOutboxSequenceAllocator>(MockBehavior.Strict);
        allocator.Setup(a => a.AllocateAsync(db, It.IsAny<CancellationToken>()))
            .Returns(async (AppDbContext context, CancellationToken ct) =>
            {
                fence.Entered.Task.IsCompletedSuccessfully.Should().Be(automatic);
                return await new DbOutboxSequenceAllocator().AllocateAsync(context, ct);
            });
        var acknowledgement = new BedClearAcknowledgementService(
            db, allocator.Object, DispatchTestDoubles.OnlineIdleReader(printer.Id),
            NullLogger<BedClearAcknowledgementService>.Instance, DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());
        var result = await acknowledgement.AcknowledgeAsync(new AcknowledgeBedClearRequest(
            job.Id, printer.Id, "operator-1", "lock-order", state.RowVersion, printer.ConfigurationRevision,
            job.RowVersion, RequireAutoDispatchEnabled: automatic));
        result.Outcome.Should().Be(BedClearAckOutcome.Accepted, result.ErrorDetail);
        allocator.VerifyAll();
        (await db.BedClearCommandRecords.SingleAsync()).JobId.Should().Be(job.Id);
    }

    private sealed class PrinterWriteFence : DbCommandInterceptor
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool InjectRefusal { get; set; }
        public int Requests { get; private set; }
        public Func<Task>? BeforeIntentRecheck { get; set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (Requests > 0 && command.Transaction is null && BeforeIntentRecheck is { } recheck &&
                command.CommandText.Contains("IdempotencyRecords", StringComparison.Ordinal))
            {
                BeforeIntentRecheck = null;
                await recheck();
            }

            return result;
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.Transaction is not null && command.CommandText.Contains("Printers", StringComparison.Ordinal) &&
                (command.CommandText.Contains("UPDATE", StringComparison.Ordinal) || command.CommandText.Contains("UPDLOCK", StringComparison.Ordinal)))
            {
                Requests++;
                Entered.TrySetResult();
                if (InjectRefusal)
                {
                    throw new PostgresException("Simulated printer contention", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable);
                }
            }

            return ValueTask.FromResult(result);
        }
    }

    private sealed class RerunInsertBarrier : SaveChangesInterceptor
    {
        public Func<Task>? AfterInsert { get; set; }

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (AfterInsert is { } wait)
            {
                AfterInsert = null;
                await wait();
            }

            return result;
        }
    }

    private static async Task AssertHistoryRerunAndTerminalAsync(
        AppDbContext db, DbContextOptions<AppDbContext> options, bool abort, RerunOrder order = RerunOrder.TerminalFirst)
    {
        await db.Database.MigrateAsync();
        var maker = new Manufacturer { Id = Guid.NewGuid(), Name = "History maker" };
        var model = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = maker.Id, Name = "History model" };
        var printer = BuildPrinter(maker.Id, model.Id);
        Guid id = printer.Id;
        string actor = CalibrationOwnerId.ToString();
        var file = new GcodeFile
        {
            Id = Guid.NewGuid(),
            Name = "older.gcode",
            FileName = "older.gcode",
            FilePath = "/gcode",
            Folder = new FolderNode { Id = Guid.NewGuid(), Path = "/gcode", FolderType = "gcode" },
            FileHash = AuthoritativeGcodeSha256,
            FileSizeBytes = AuthoritativeGcodeBytes.Length,
        };
        var original = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = file.Name,
            AssignedPrinterId = id,
            Status = PrintJobStatus.Completed,
            GcodeFile = file,
            GcodeContentSha256 = file.FileHash,
            ActualEndTime = DateTime.UtcNow.AddHours(-1),
        };
        var current = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "live.gcode",
            AssignedPrinterId = id,
            Status = PrintJobStatus.Starting,
            QueuePosition = 1,
            ActualStartTime = DateTime.UtcNow,
            Copies = 1,
            JobKind = JobKind.Standard,
        };
        var attempt = new QueueDispatchAttempt
        {
            Id = Guid.NewGuid(),
            PrinterId = id,
            PrintJobId = current.Id,
            PrinterConfigRevision = printer.ConfigurationRevision,
            PrinterEndpointHashAtClaim = ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl),
            AttemptNumber = 1,
            ActorSubject = actor,
            StartPathKind = "Manual",
            ClaimedAtUtc = DateTime.UtcNow,
            UpdatedAtUtc = DateTime.UtcNow,
        };
        db.AddRange(maker, model, printer, original, current, attempt,
            new PrinterDispatchState { PrinterId = id, ActiveJobId = current.Id, ActiveDispatchAttemptId = attempt.Id });
        await db.SaveChangesAsync();
        var claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(id));
        (await claims.RecordBackendAcceptedAsync(attempt.Id, "live-uid", current.Name)).Should().BeTrue();
        db.ChangeTracker.Clear();

        var library = Directory.CreateTempSubdirectory("pf-rerun-");
        try
        {
            await File.WriteAllBytesAsync(Path.Join(library.CreateSubdirectory("gcode").FullName, file.FileName), AuthoritativeGcodeBytes);
            var storage = Mock.Of<IStoragePathService>(s => s.GetGcodeStorageDirectory() == library.FullName);
            var access = new Mock<IQueueResourceAuthorizationService>();
            access.Setup(a => a.CanActorAccessJobAsync(actor, It.IsAny<Guid>(), PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            access.Setup(a => a.CanActorAccessPrinterAsync(actor, id, PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            access.Setup(a => a.CanActorAccessGcodeFileAsync(actor, file.Id, PrinterGroupAccessLevel.Submit, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            access.Setup(a => a.CanAccessPrinterAsync(It.IsAny<ClaimsPrincipal>(), id, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var fence = new PrinterWriteFence();
            var barrier = new RerunInsertBarrier();
            await using var rerunDb = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>(options).AddInterceptors(fence, barrier).Options);
            bool? lockedAtReopen = null;
            Mock.Get(storage).Setup(s => s.GetGcodeStorageDirectory()).Returns(() =>
            {
                if (rerunDb.Database.CurrentTransaction is not null && rerunDb.IdempotencyRecords.Local.Any())
                {
                    lockedAtReopen ??= fence.Entered.Task.IsCompletedSuccessfully;
                }

                return library.FullName;
            });
            var positions = new Mock<IQueuePositionAllocator>(MockBehavior.Strict);
            positions.Setup(p => p.AllocateAsync(id, It.IsAny<CancellationToken>())).Returns(async (Guid? printerId, CancellationToken ct) =>
            {
                if (db.Database.IsSqlite() && order == RerunOrder.TerminalFirst)
                {
                    // BEGIN IMMEDIATE already excludes any independent writer before the insert.
                    await using var peer = new AppDbContext(options);
                    ((SqliteConnection)peer.Database.GetDbConnection()).DefaultTimeout = 1;
                    var busy = await Assert.ThrowsAsync<SqliteException>(() => peer.Database.BeginTransactionAsync(ct));
                    busy.SqliteErrorCode.Should().Be(6, "the fixture uses a shared SQLite cache (SQLITE_LOCKED)");
                }

                return await new QueuePositionAllocator(rerunDb).AllocateAsync(printerId, ct);
            });
            var protector = new EphemeralDataProtectionProvider();
            PrintJobManagementService RerunService(AppDbContext context, IQueuePositionAllocator positionAllocator) => new(
                new EfPrintJobManagementRepository(context), NullLogger<PrintJobManagementService>.Instance,
                Mock.Of<IPrintersService>(), storage, CreateHubContext(), Mock.Of<IStoredFileOperationsService>(),
                Mock.Of<IPrinterStatusCacheReader>(), appDbContext: context, outboxSequenceAllocator: new DbOutboxSequenceAllocator(),
                queuePositionAllocator: positionAllocator, resourceAuthorization: access.Object,
                integrityVerifier: new StoredGcodeIntegrityVerifier(storage), dataProtectionProvider: protector);
            var service = RerunService(rerunDb, positions.Object);
            var identity = Assert.IsType<HistoryRerunIdentity>((await service.GetQueueHistoryAsync()).Entries.Single().RerunIdentity)
                with
            { IntentId = Guid.NewGuid(), ActorId = CalibrationOwnerId };

            // Server writers can overlap. Stop the terminal writer with the printer locked until
            // the rerun requests that row. SQLite serializes writers at transaction entry.
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            CancellationToken token = deadline.Token;
            var beforeSequence = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var terminalCommitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            bool concurrent = !db.Database.IsSqlite() && order == RerunOrder.TerminalFirst;
            var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var backend = new Mock<IPrintersService>(MockBehavior.Strict);
            backend.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    sent.TrySetResult();
                    if (order == RerunOrder.SlowVerification)
                    {
                        await reply.Task.WaitAsync(token);
                    }

                    return BackendControlOutcome.Accepted();
                });
            var allocator = new Mock<IDbOutboxSequenceAllocator>(MockBehavior.Strict);
            allocator.Setup(a => a.AllocateAsync(It.IsAny<AppDbContext>(), It.IsAny<CancellationToken>()))
                .Returns(async (AppDbContext context, CancellationToken ct) =>
                {
                    if (!abort || backend.Invocations.Count != 0)
                    {
                        beforeSequence.TrySetResult();
                        if (concurrent)
                        {
                            await fence.Entered.Task.WaitAsync(token);
                        }
                    }

                    return await new DbOutboxSequenceAllocator().AllocateAsync(context, ct);
                });
            async Task SettleAsync()
            {
                if (abort)
                {
                    var contexts = new Mock<IDbContextFactory<AppDbContext>>();
                    contexts.Setup(c => c.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new AppDbContext(options));
                    var controls = new OperatorPrintControlService(contexts.Object, backend.Object, access.Object, allocator.Object,
                        NullLogger<OperatorPrintControlService>.Instance, TimeProvider.System);
                    var user = CreateJobQueueController(service, Mock.Of<IBedClearAcknowledgementService>(), db).User;
                    (await controls.ExecuteAsync(user, id, BackendControlOperation.Abort, token)).Accepted.Should().BeTrue();
                    backend.Verify(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
                    backend.VerifyNoOtherCalls();
                }
                else
                {
                    var completion = new PrintJobCompletionService(db, CreateHubContext(),
                        NullLogger<PrintJobCompletionService>.Instance, sequenceAllocator: allocator.Object);
                    (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(current.Name), token)).Should().BeTrue();
                }

                terminalCommitted.TrySetResult();
            }

            async Task<QueuedPrintJobDto> RerunAsync() => await service.RerunFromHistoryAsync(original.Id, actor, identity, token);
            QueuedPrintJobDto copy;
            if (order == RerunOrder.SlowVerification)
            {
                // Stop after insertion at the second verification boundary until the direct send.
                var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                barrier.AfterInsert = async () =>
                {
                    inserted.TrySetResult();
                    await sent.Task.WaitAsync(token);
                };
                var rerun = RerunAsync();
                if (await Task.WhenAny(rerun, inserted.Task).WaitAsync(token) == rerun)
                {
                    await rerun;
                    Assert.Fail("The rerun did not reach post-insert verification.");
                }

                var terminal = SettleAsync();
                try
                {
                    copy = await rerun;
                    sent.Task.IsCompletedSuccessfully.Should().BeTrue();
                    await using var observer = new AppDbContext(options);
                    var completion = new PrintJobCompletionService(observer, CreateHubContext(),
                        NullLogger<PrintJobCompletionService>.Instance, sequenceAllocator: new DbOutboxSequenceAllocator());
                    (await completion.MarkCurrentJobAsCompletedAsync(id, "standby", new(current.Name), token)).Should().BeFalse();
                    (await observer.QueueDispatchOutbox.CountAsync(e => e.AttemptId == attempt.Id && e.FailureCode == "abort_in_flight", token))
                        .Should().Be(1);
                }
                finally
                {
                    reply.TrySetResult();
                    await terminal;
                }
            }
            else if (order == RerunOrder.TerminalFirst)
            {
                Task terminal = SettleAsync();
                if (!concurrent || await Task.WhenAny(terminal, beforeSequence.Task) == terminal)
                {
                    await terminal;
                }

                beforeSequence.Task.IsCompletedSuccessfully.Should().BeTrue();
                fence.BeforeIntentRecheck = async () => await terminalCommitted.Task.WaitAsync(token);
                var rerun = RerunAsync();
                await Task.WhenAll(terminal, rerun);
                copy = await rerun;
            }
            else
            {
                await SettleAsync();
                var initialSequence = await db.OutboxSequenceStates.Select(s => s.NextSequence).SingleAsync(token);
                var initialRevision = await db.PrinterDispatchStates.AsNoTracking().Select(s => s.QueueRevision).SingleAsync(token);
                var initialPosition = await db.QueuePositionStates.Select(s => (int?)s.NextPosition).SingleOrDefaultAsync(token);
                // SQLite exercises the rollback policy with an injected SQLSTATE. On each server,
                // a real printer owner holds the row throughout all refused attempts.
                await using var holder = new AppDbContext(options);
                fence.InjectRefusal = db.Database.IsSqlite();
                await using var held = fence.InjectRefusal ? null : await holder.Database.BeginTransactionAsync(token);
                if (held is not null)
                {
                    await BackendControlCommandConsumerService.LockPrinterAsync(holder, id, token);
                }

                async Task VerifyRollbackAndReleaseAsync()
                {
                    rerunDb.Database.CurrentTransaction.Should().BeNull();
                    rerunDb.ChangeTracker.Entries().Should().BeEmpty();
                    (await db.IdempotencyRecords.AnyAsync(token)).Should().BeFalse();
                    (await db.PrintJobs.CountAsync(token)).Should().Be(2);
                    (await db.OutboxSequenceStates.Select(s => s.NextSequence).SingleAsync(token)).Should().Be(initialSequence);
                    (await db.PrinterDispatchStates.AsNoTracking().Select(s => s.QueueRevision).SingleAsync(token)).Should().Be(initialRevision);
                    (await db.QueuePositionStates.Select(s => (int?)s.NextPosition).SingleOrDefaultAsync(token)).Should().Be(initialPosition);
                    if (held is not null)
                    {
                        await held.RollbackAsync(token);
                    }

                    fence.InjectRefusal = false;
                }

                if (order == RerunOrder.IntentWinner)
                {
                    string? winner = null;
                    fence.BeforeIntentRecheck = async () =>
                    {
                        await VerifyRollbackAndReleaseAsync();
                        await using var peer = new AppDbContext(options);
                        winner = (await RerunService(peer, new QueuePositionAllocator(peer))
                            .RerunFromHistoryAsync(original.Id, actor, identity, token)).Id;
                        File.Delete(Path.Join(library.FullName, "gcode", file.FileName));
                    };
                    copy = await RerunAsync();
                    copy.ReplayedExistingCopy.Should().BeTrue();
                    copy.Id.Should().Be(winner);
                    fence.Requests.Should().Be(1);
                    positions.Verify(p => p.AllocateAsync(id, It.IsAny<CancellationToken>()), Times.Once);
                }
                else
                {
                    await Assert.ThrowsAsync<QueueSemanticConflictException>(RerunAsync);
                    fence.Requests.Should().Be(2);
                    positions.Verify(p => p.AllocateAsync(id, It.IsAny<CancellationToken>()), Times.Exactly(2));
                    await VerifyRollbackAndReleaseAsync();
                    copy = await RerunAsync();
                    copy.ReplayedExistingCopy.Should().BeFalse();
                }
            }

            positions.VerifyAll();
            lockedAtReopen.Should().BeFalse("History must not take the printer row across the second hash");
            fence.Entered.Task.IsCompletedSuccessfully.Should().BeTrue();
            var replay = await service.RerunFromHistoryAsync(original.Id, actor, identity, token);
            replay.Id.Should().Be(copy.Id);
            replay.ReplayedExistingCopy.Should().BeTrue();
            db.ChangeTracker.Clear();
            (await db.IdempotencyRecords.SingleAsync()).ResponseStatusCode.Should().Be(200);
            var queued = await db.PrintJobs.SingleAsync(j => j.Id != original.Id && j.Id != current.Id);
            queued.Id.ToString().Should().Be(copy.Id);
            queued.Status.Should().Be(PrintJobStatus.Queued);
            (await db.QueueDispatchOutbox.CountAsync(e => e.AggregateId == queued.Id &&
                e.EventType == QueueLifecycleEventWriter.EventTypeJobQueued)).Should().Be(1);
            var settled = await db.PrintJobs.SingleAsync(j => j.Id == current.Id);
            settled.Status.Should().Be(abort ? PrintJobStatus.Queued : PrintJobStatus.Completed);
            settled.CompletedCopies.Should().Be(abort ? 0 : 1);
            (await db.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
            string expected = abort ? QueueLifecycleEventWriter.EventTypeJobAborted : DispatchClaimService.EventTypeJobCompleted;
            (await db.QueueDispatchOutbox.CountAsync(e => e.AggregateId == current.Id && e.EventType == expected)).Should().Be(1);
            string unexpected = abort ? DispatchClaimService.EventTypeJobCompleted : QueueLifecycleEventWriter.EventTypeJobAborted;
            (await db.QueueDispatchOutbox.AnyAsync(e => e.AggregateId == current.Id && e.EventType == unexpected)).Should().BeFalse();
        }
        finally
        {
            library.Delete(recursive: true);
        }
    }

    private static async Task AssertPopulatedAbortUpgradeAsync(AppDbContext db)
    {
        await db.Database.MigrateAsync();
        var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Abort upgrade" };
        var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Abort upgrade", ManufacturerId = manufacturer.Id };
        db.AddRange(manufacturer, model);
        var expected = new Dictionary<Guid, long?>();
        foreach (string scenario in new[] { "pending", "processing", "nonowner" })
        {
            Printer printer = BuildPrinter(manufacturer.Id, model.Id);
            printer.Name = scenario;
            var job = new PrintJob
            {
                Id = Guid.NewGuid(),
                Name = scenario,
                AssignedPrinterId = printer.Id,
                Status = PrintJobStatus.Starting,
                QueuePosition = 1,
                JobKind = JobKind.Standard,
                CreatorSubject = CalibrationOwnerId.ToString(),
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                QueuedAt = DateTime.UtcNow,
            };
            var attempt = new QueueDispatchAttempt
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                PrintJobId = job.Id,
                PrinterConfigRevision = printer.ConfigurationRevision,
                AttemptNumber = 1,
                ActorSubject = CalibrationOwnerId.ToString(),
                StartPathKind = "Manual",
                ClaimedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            var state = new PrinterDispatchState { PrinterId = printer.Id, ActiveJobId = job.Id, ActiveDispatchAttemptId = attempt.Id };
            db.AddRange(printer, job, attempt, state);
            await db.SaveChangesAsync();
            var claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(printer.Id));
            (await claims.RecordBackendAcceptedAsync(attempt.Id, scenario == "pending" ? null : scenario)).Should().BeTrue();
            await SeedLegacyControlAsync(CreateManagementService(db), job, abort: true);
            if (scenario == "processing")
            {
                var receipt = await db.QueueDispatchOutbox.SingleAsync(
                    c => c.AttemptId == attempt.Id && c.EventType == BackendControlCommandConsumerService.EventType);
                receipt.Status = QueueOutboxEventStatus.Processing;
                receipt.LastAttemptedAtUtc = DateTime.UtcNow;
            }
            else if (scenario == "nonowner")
            {
                state.ActiveDispatchAttemptId = null;
                state.ActiveJobId = null;
            }

            await db.SaveChangesAsync();
            expected.Add(attempt.Id, scenario == "nonowner" ? null : printer.Revision);
        }

        db.ChangeTracker.Clear();
        IMigrator migrator = db.GetService<IMigrator>();
        string previous = db.Database.GetMigrations().Single(m => m.EndsWith("_AddToolheadCurrentSpoolSource", StringComparison.Ordinal));
        await migrator.MigrateAsync(previous);
        (await db.Database.GetAppliedMigrationsAsync()).Last().Should().Be(previous);
        await migrator.MigrateAsync();
        var upgraded = await db.QueueDispatchAttempts.AsNoTracking().ToListAsync();
        upgraded.Should().HaveCount(3).And.OnlyContain(a => a.TerminalAtUtc != null &&
            a.BackendCallPhase == DispatchBackendCallPhase.Accepted && a.PrinterEndpointHashAtClaim == null);
        upgraded.ToDictionary(a => a.Id, a => a.LegacyControlPrinterRevision).Should().Equal(expected);
        (await db.QueueDispatchOutbox.Where(c => c.EventType == BackendControlCommandConsumerService.EventType)
            .Select(c => c.Status).ToListAsync()).Should().BeEquivalentTo(
                new[] { QueueOutboxEventStatus.Pending, QueueOutboxEventStatus.Processing, QueueOutboxEventStatus.Pending });
    }

    [Fact]
    [Trait("Category", "Docker")]
    public async Task SqlServer_AbortLock_AllowsSequenceOwningAssignmentButExcludesPrinterEdits()
    {
        string? configured = Environment.GetEnvironmentVariable("PFARM_TEST_SQLSERVER_CONN");
        Assert.False(string.IsNullOrWhiteSpace(configured), "Set PFARM_TEST_SQLSERVER_CONN to an isolated test SQL Server.");
        var connection = new SqlConnectionStringBuilder(configured)
        {
            InitialCatalog = $"AbortLock_{Guid.NewGuid():N}",
            Pooling = false,
        };
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlServer(connection.ConnectionString, sql => sql.MigrationsAssembly("Farm.Migrations.SqlServer")).Options;
        await using var db = new AppDbContext(options);
        try
        {
            await db.Database.MigrateAsync();
            await db.Database.ExecuteSqlRawAsync("ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF");
            (await db.Database.SqlQueryRaw<int>(
                "SELECT CAST(is_read_committed_snapshot_on AS int) AS [Value] FROM sys.databases WHERE database_id = DB_ID()")
                .SingleAsync()).Should().Be(0);
            var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Abort lock" };
            var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Abort lock", ManufacturerId = manufacturer.Id };
            Printer printer = BuildPrinter(manufacturer.Id, model.Id);
            var job = new PrintJob
            {
                Id = Guid.NewGuid(),
                Name = "Waiting",
                AssignedPrinterId = printer.Id,
                Status = PrintJobStatus.Queued,
                QueuePosition = 1,
                JobKind = JobKind.Standard,
                Priority = (int)PrintJobPriority.Normal,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
                QueuedAt = DateTime.UtcNow,
            };
            db.AddRange(manufacturer, model, printer, job, new PrinterDispatchState { PrinterId = printer.Id });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            CancellationToken ct = deadline.Token;
            await using var abort = new AppDbContext(options);
            await using var registration = await abort.Database.BeginTransactionAsync(ct);
            await BackendControlCommandConsumerService.LockPrinterAsync(abort, printer.Id, ct);
            await using (var concurrent = new AppDbContext(options))
            {
                await using var edit = await concurrent.Database.BeginTransactionAsync(ct);
                await concurrent.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT 1000", ct);
                Func<Task> change = async () => await concurrent.Printers.Where(p => p.Id == printer.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(p => p.BackendPort, 8888), ct);
                var failure = await Assert.ThrowsAsync<InvalidOperationException>(change);
                Assert.IsType<SqlException>(failure.InnerException).Number.Should().Be(1222);
            }

            // Hold the sequence as UpdateJob does before its save-time destination read.
            // Registration must wait for it without blocking that shared printer read.
            Task<long> registrationSequence;
            await using (var assignment = await db.Database.BeginTransactionAsync(ct))
            {
                await BackendControlCommandConsumerService.LockObservationWritesAsync(db, ct);
                registrationSequence = new DbOutboxSequenceAllocator().AllocateAsync(abort, ct);
                registrationSequence.IsCompleted.Should().BeFalse();
                await CreateQueueService(db).UpdateJobAsync(job.Id, new UpdatePrintJobStatusDto
                {
                    Status = PrintJobStatus.Assigned,
                    IfMatchJobRowVersion = Convert.ToBase64String(job.RowVersion!),
                }, ct);
                registrationSequence.IsCompleted.Should().BeFalse();
                await assignment.CommitAsync(ct);
            }

            long next = await registrationSequence;
            await registration.RollbackAsync(ct);
            await using var committed = new AppDbContext(options);
            (await committed.PrintJobs.SingleAsync(j => j.Id == job.Id, ct)).Status.Should().Be(PrintJobStatus.Assigned);
            QueueDispatchOutbox update = await committed.QueueDispatchOutbox.SingleAsync(e => e.AggregateId == job.Id, ct);
            update.EventType.Should().Be(QueueLifecycleEventWriter.EventTypeJobUpdated);
            update.Sequence.Should().Be(next - 1);
            (await committed.OutboxSequenceStates.SingleAsync(ct)).NextSequence.Should().Be(update.Sequence);
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task ReassignJob_DestinationPositionOccupied_AllocatesUniqueTailPosition()
    {
        await using AppDbContext context = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(context, withAck: false);
        Printer sourcePrinter = await context.Printers.SingleAsync(
            candidate => candidate.Id == fixture.PrinterId);
        Printer destination = BuildPrinter(
            sourcePrinter.ManufacturerId,
            sourcePrinter.ModelId);
        context.Printers.Add(destination);
        context.PrinterDispatchStates.Add(new PrinterDispatchState
        {
            PrinterId = destination.Id,
        });
        var destinationHead = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "destination-head",
            AssignedPrinterId = destination.Id,
            Status = PrintJobStatus.Assigned,
            JobKind = JobKind.Standard,
            Priority = (int)PrintJobPriority.Normal,
            QueuePosition = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        var moving = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "moving",
            AssignedPrinterId = sourcePrinter.Id,
            Status = PrintJobStatus.Assigned,
            JobKind = JobKind.Standard,
            Priority = (int)PrintJobPriority.Normal,
            QueuePosition = 2,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        context.PrintJobs.AddRange(destinationHead, moving);
        context.QueuePositionStates.Add(new QueuePositionState
        {
            ScopeId = destination.Id,
            NextPosition = 1,
        });
        await context.SaveChangesAsync();

        JobQueuePrintJobDto? updated = await CreateQueueService(context).UpdateJobAsync(
            moving.Id,
            new UpdatePrintJobStatusDto
            {
                AssignedPrinterId = destination.Id,
                IfMatchJobRowVersion = Convert.ToBase64String(moving.RowVersion!),
            },
            CancellationToken.None);

        updated.Should().NotBeNull();
        updated!.AssignedPrinterId.Should().Be(destination.Id);
        updated.QueuePosition.Should().Be(2);
        context.ChangeTracker.Clear();
        List<int> positions = await context.PrintJobs
            .Where(job =>
                job.AssignedPrinterId == destination.Id &&
                (job.Status == PrintJobStatus.Queued ||
                 job.Status == PrintJobStatus.Assigned))
            .Select(job => job.QueuePosition)
            .ToListAsync();
        positions.Should().OnlyHaveUniqueItems();
    }

    // =========================================================================
    // Terminal lifecycle events — outbox correctness
    // =========================================================================

    [Theory]
    [InlineData("first", false, true)]
    [InlineData("late", false, true)]
    [InlineData("first", true, true)]
    [InlineData("late", true, true)]
    [InlineData("first", true, false)]
    [InlineData("late", true, false)]
    [InlineData("port", false, false)]
    [InlineData("paused-aba", false, false)]
    [InlineData("printing-aba", false, false)]
    [InlineData("printing", true, true)]
    [InlineData("printing", true, false)]
    [InlineData("first", false, false)]
    [InlineData("metadata-stop", false, false)]
    [InlineData("metadata-retry", true, false)]
    [InlineData("metadata-aba", false, false)]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_PrusaStopped_OnlyConsumesCommittedSameSourceReceipt(
        string scenario, bool rollback, bool invalidateDuringWrite)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        Printer printer = await seed.Printers.SingleAsync();
        printer.BackendPort = scenario == "port" ? 8888 : 80;
        await seed.SaveChangesAsync();
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(id));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid", "model.gcode")).Should().BeTrue();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("Lost response"));
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(seed), Mock.Of<IBedClearAcknowledgementService>(), seed,
            controls: CreateOperatorControls(id, printers.Object, new ManualTimeProvider()));
        async Task AbortAsync() =>
            (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        async Task<bool> RetainedAsync()
        {
            await using AppDbContext fresh = CreateContext();
            QueueDispatchOutbox row = await fresh.QueueDispatchOutbox.SingleAsync(
                c => c.EventType == BackendControlCommandConsumerService.ObservationEventType);
            return BackendControlCommandConsumerService.ReadAbort(row.PayloadJson, claim.Attempt)!.CancellationObserved;
        }

        bool late = scenario == "late";
        bool aba = scenario.EndsWith("-aba", StringComparison.Ordinal);
        bool mismatch = aba || scenario == "port";
        var interceptor = new CancellationReceiptInterceptor(late ? AbortAsync : null, rollback);
        var completion = new Mock<IPrintJobCompletionService>();
        await using var poller = new PrusaTerminalPolls(seed, id, completion.Object);
        var observations = new List<PrinterTerminalObservation>();
        int rollbacks = 0;
        completion.Setup(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(), It.IsAny<PrinterTerminalObservation>(),
            It.IsAny<CancellationToken>())).Returns<Guid, string, PrinterTerminalObservation, CancellationToken>(
            async (_, reason, observed, token) =>
            {
                observations.Add(observed);
                await using AppDbContext db = CreateContext(interceptor);
                try
                {
                    return await CreateCompletionService(db).MarkCurrentJobAsFailedAsync(id, reason, observed, token);
                }
                catch (InvalidOperationException ex) when (ex.Message == "marker commit rejected")
                {
                    rollbacks++;
                    throw;
                }
                finally
                {
                    if (observations.Count == 1 && invalidateDuringWrite)
                    {
                        poller.Invalidate();
                    }
                }
            });

        string? printingUrl = scenario == "port" ? printer.BackendUrl : null;
        await poller.TickAsync(scenario is "printing-aba" or "printing" ? "PRINTING" : "PAUSED", printingUrl);
        if (aba)
        {
            long revision = printer.Revision;
            string url = printer.ServerUrl;
            printer.ServerUrl = "http://other.invalid";
            await seed.SaveChangesAsync();
            poller.Invalidate();
            printer.ServerUrl = url;
            await seed.SaveChangesAsync();
            poller.Invalidate();
            printer.Revision.Should().BeGreaterThan(revision);
        }

        if (!late)
        {
            await AbortAsync();
        }

        if (scenario is "metadata-stop" or "metadata-aba")
        {
            poller.EnableInfoUpdate();
        }

        await poller.TickAsync("STOPPED", printingUrl);
        if (rollback)
        {
            poller.Cache.GetSnapshot(id)!.Status.UncommittedStopAttemptId.Should()
                .Be(invalidateDuringWrite ? null : claim.Attempt.Id);
        }

        bool retained = await RetainedAsync();
        int beforeRetry = observations.Count;
        bool? committed = observations.FirstOrDefault()?.PollCommitted;
        if (scenario == "metadata-retry")
        {
            poller.EnableInfoUpdate();
        }

        await poller.TickAsync("STOPPED", printingUrl);
        bool retried = await RetainedAsync();
        if (scenario.StartsWith("metadata-", StringComparison.Ordinal))
        {
            (await seed.Printers.AsNoTracking().SingleAsync()).NozzleDiameter.Should().Be(0.6);
        }

        printers.Verify(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        rollbacks.Should().Be(rollback ? 1 : 0);
        (await seed.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
        if (mismatch)
        {
            observations.Should().BeEmpty();
            retained.Should().BeFalse();
            retried.Should().BeFalse();
            poller.VerifyPolls(3);
            return;
        }

        beforeRetry.Should().Be(1);
        committed.Should().Be(!rollback);
        retained.Should().Be(!rollback);
        observations.Should().HaveCount(rollback ? 2 : 1);
        observations.Last().PollCommitted.Should().BeTrue();
        retried.Should().BeTrue();
        poller.VerifyPolls(3);
    }

    [Theory]
    [InlineData(null, "READY", false, 1)]
    [InlineData(null, "IDLE", true, 1)]
    [InlineData("control_unsupported", "IDLE", false, 1, true)]
    [InlineData("control_unsupported", "READY", true, 1)]
    [InlineData("control_unsupported", "READY", false, 1)]
    [InlineData("abort_not_sent", "READY", false, 1, true)]
    [InlineData("abort_not_sent", "IDLE", true, 1)]
    [InlineData("abort_not_sent", "IDLE", false, 1)]
    [InlineData(null, "IDLE", false, 2)]
    [InlineData("abort_not_sent", "READY", true, 2)]
    [InlineData("control_unsupported", "IDLE", false, 2, true)]
    [InlineData("control_unsupported", "READY", false, 1, false, true)]
    [InlineData("abort_not_sent", "IDLE", true, 1, false, true)]
    [InlineData("control_unsupported", "READY", false, 1, true, false, true)]
    [InlineData("abort_not_sent", "IDLE", false, 2, false, false, true)]
    [InlineData(null, "READY", false, 1, false, false, true)]
    [Trait("Category", "DbHeavy")]
    public Task TerminalEvent_PrusaStoppedRollback_DoesNotCreditIdleAfterFenceRetires(
        string? rejection, string idle, bool invalidateDuringWrite, int copies, bool scanAtStop = false, bool timedOut = false,
        bool offlineStop = false) =>
        CheckStoppedRollbackAsync(rejection, idle, invalidateDuringWrite, copies, scanAtStop, timedOut, offlineStop);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task TerminalEvent_PrusaEditDuringRollback_DoesNotCreditIdle() =>
        CheckStoppedRollbackAsync(null, "READY", invalidateDuringWrite: true, copies: 1, editDuringRollback: true);

    private async Task CheckStoppedRollbackAsync(
        string? rejection, string idle, bool invalidateDuringWrite, int copies, bool scanAtStop = false, bool timedOut = false,
        bool offlineStop = false, bool editDuringRollback = false)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink, copies: copies);
        Guid id = fixture.PrinterId;
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(id));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendCallStartedAsync(claim.Attempt!.Id)).Should().BeTrue();
        (await claims.RecordBackendAcceptedAsync(claim.Attempt.Id, "uid", "model.gcode")).Should().BeTrue();
        seed.ChangeTracker.Clear();
        PrintJob accepted = await seed.PrintJobs.SingleAsync();
        accepted.ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        await seed.SaveChangesAsync();

        var completion = new Mock<IPrintJobCompletionService>();
        await using var poller = new PrusaTerminalPolls(seed, id, completion.Object);
        var interceptor = new CancellationReceiptInterceptor(null, reject: true, requiredMarker: rejection is null ? null : claim.Attempt);
        async Task ScanAsync(string? raw, string? normalized)
        {
            PrinterStatusDto cached = poller.Cache.GetSnapshot(id)!.Status;
            cached.IsOnline.Should().Be(raw is not null && !(offlineStop && raw == "STOPPED"));
            cached.RawActivityState.Should().Be(raw);
            cached.State.Should().Be(normalized);
            JsonSerializer.Serialize(cached, JsonSerializerOptions.Web).Should().NotContain(claim.Attempt.Id.ToString());
            await using AppDbContext worker = CreateContext();
            (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(0);
        }

        bool rolledBack = false;
        completion.Setup(c => c.MarkCurrentJobAsFailedAsync(id, It.IsAny<string>(), It.IsAny<PrinterTerminalObservation>(),
            It.IsAny<CancellationToken>())).Returns<Guid, string, PrinterTerminalObservation, CancellationToken>(
            async (_, reason, observed, token) =>
            {
                await using AppDbContext db = CreateContext(interceptor);
                try
                {
                    return await CreateCompletionService(db).MarkCurrentJobAsFailedAsync(id, reason, observed, token);
                }
                catch (InvalidOperationException ex) when (ex.Message == "marker commit rejected")
                {
                    rolledBack = true;
                    if (editDuringRollback)
                    {
                        (await seed.Printers.SingleAsync()).Notes = "Changed before cache publication";
                        await seed.SaveChangesAsync();
                    }

                    if (invalidateDuringWrite)
                    {
                        poller.Invalidate();
                    }

                    throw;
                }
            });
        completion.Setup(c => c.MarkCurrentJobAsCompletedAsync(id, It.IsAny<string>(), It.IsAny<PrinterTerminalObservation>(),
            It.IsAny<CancellationToken>())).Returns<Guid, string, PrinterTerminalObservation, CancellationToken>(
            async (_, state, observed, token) =>
            {
                await using AppDbContext db = CreateContext();
                return await CreateCompletionService(db).MarkCurrentJobAsCompletedAsync(id, state, observed, token);
            });

        await poller.TickAsync("PRINTING");
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        if (rejection is null)
        {
            await poller.TickAsync("STOPPED", offline: offlineStop);
        }
        else
        {
            printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .Returns(async () =>
                {
                    await poller.TickAsync("STOPPED", offline: offlineStop);
                    return BackendControlOutcome.Rejected(rejection, "Rejected");
                });
            JobQueueController controller = CreateJobQueueController(
                CreateManagementService(seed), Mock.Of<IBedClearAcknowledgementService>(), seed,
                controls: CreateOperatorControls(id, printers.Object, new ManualTimeProvider()));
            IActionResult response = await controller.AbortPrintAsync(fixture.JobId);
            printers.Verify(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
            response.Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(rejection == "abort_not_sent" ? 503 : 502);
            var receipt = await seed.QueueDispatchOutbox.AsNoTracking().SingleAsync(
                c => c.EventType == BackendControlCommandConsumerService.ObservationEventType);
            receipt.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
            receipt.FailureCode.Should().Be(rejection);
            BackendControlCommandConsumerService.ReadAbort(receipt.PayloadJson, claim.Attempt)!.CancellationObserved.Should().BeFalse();
        }

        rolledBack.Should().Be(!offlineStop);
        (await seed.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
        if (scanAtStop)
        {
            await ScanAsync("STOPPED", "Complete");
        }

        if (timedOut)
        {
            await poller.TickAsync(null);
            await ScanAsync(null, null);
        }

        await poller.TickAsync(idle);
        if (rejection is not null || offlineStop || editDuringRollback)
        {
            await ScanAsync(idle, "Idle");
            await poller.TickAsync(idle);
            await ScanAsync(idle, "Idle");
            (await seed.QueueOperationAudits.AnyAsync(a => a.Operation == QueueAuditOperations.Reconciliation)).Should().BeFalse();
        }

        var successes = seed.QueueDispatchOutbox.AsNoTracking().Where(c => c.AggregateId == fixture.JobId &&
            (c.EventType == QueueLifecycleEventWriter.EventTypeJobCompleted || c.EventType == QueueLifecycleEventWriter.EventTypeJobCopyCompleted));
        PrintJob job = await seed.PrintJobs.AsNoTracking().SingleAsync();
        job.Status.Should().Be(PrintJobStatus.Printing);
        job.CompletedCopies.Should().Be(0);
        var lease = await seed.PrinterDispatchStates.AsNoTracking().SingleAsync();
        lease.ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
        lease.ActiveJobId.Should().Be(fixture.JobId);
        (await successes.CountAsync()).Should().Be(0);
        completion.Verify(c => c.MarkCurrentJobAsCompletedAsync(id, It.IsAny<string>(), It.IsAny<PrinterTerminalObservation>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // Only a new active observation can legitimately establish a completion baseline.
        await poller.TickAsync("PRINTING");
        await poller.TickAsync(idle);
        job = await seed.PrintJobs.AsNoTracking().SingleAsync();
        job.Status.Should().Be(copies == 1 ? PrintJobStatus.Completed : PrintJobStatus.Queued);
        job.CompletedCopies.Should().Be(1);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await successes.SingleAsync()).EventType.Should().Be(copies == 1
            ? QueueLifecycleEventWriter.EventTypeJobCompleted
            : QueueLifecycleEventWriter.EventTypeJobCopyCompleted);
        poller.VerifyPolls((rejection is null && !offlineStop && !editDuringRollback ? 5 : 6) + (timedOut ? 1 : 0));
        printers.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("STOPPED")]
    [InlineData("FINISHED")]
    [InlineData(null)]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_PrusaOfflineGap_OnlyFreshFinishedCreditsThePrint(string? offline)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(id));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendCallStartedAsync(claim.Attempt!.Id)).Should().BeTrue();
        (await claims.RecordBackendAcceptedAsync(claim.Attempt.Id, "uid", "model.gcode")).Should().BeTrue();
        seed.ChangeTracker.Clear();
        (await seed.PrintJobs.SingleAsync()).ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        await seed.SaveChangesAsync();
        var completion = new Mock<IPrintJobCompletionService>(MockBehavior.Strict);
        await using var poller = new PrusaTerminalPolls(seed, id, completion.Object);
        async Task<int> ScanAsync()
        {
            await using AppDbContext worker = CreateContext();
            return await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
                poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler);
        }

        await poller.TickAsync("PRINTING");
        await poller.TickAsync(offline, offline: true);
        (await ScanAsync()).Should().Be(0);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
        await poller.TickAsync("FINISHED");
        (await ScanAsync()).Should().Be(1);
        (await ScanAsync()).Should().Be(0);
        PrintJob job = await seed.PrintJobs.AsNoTracking().SingleAsync();
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await seed.QueueDispatchOutbox.CountAsync(e => e.AggregateId == fixture.JobId &&
            e.EventType == QueueLifecycleEventWriter.EventTypeJobCompleted)).Should().Be(1);
        completion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_PrusaOfflineStopBeforeClaim_OnlyAnotherStopBlocksLaterIdle(bool anotherStop)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        var completion = new Mock<IPrintJobCompletionService>(MockBehavior.Strict);
        await using var poller = new PrusaTerminalPolls(seed, id, completion.Object);
        await poller.TickAsync("STOPPED", offline: true);
        await poller.TickAsync("READY");
        DispatchClaimService claims = CreateClaim(seed, poller.Cache);
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        (await claims.RecordBackendCallStartedAsync(claim.Attempt!.Id)).Should().BeTrue();
        (await claims.RecordBackendAcceptedAsync(claim.Attempt.Id, "uid", "model.gcode")).Should().BeTrue();
        seed.ChangeTracker.Clear();
        (await seed.PrintJobs.SingleAsync()).ActualStartTime = DateTime.UtcNow.AddMinutes(-10);
        await seed.SaveChangesAsync();

        // No online PRINTING poll between the two stops. Only the second stop concerns this lease.
        if (anotherStop)
        {
            await poller.TickAsync("STOPPED", offline: true);
        }

        await poller.TickAsync("READY");
        await poller.TickAsync("IDLE");
        await using AppDbContext worker = CreateContext();
        (await CreateCompletionService(worker).SyncOrphanedPrintingJobsAsync(
            poller.Cache.GetSnapshot, QueueActorIdentity.Scheduler)).Should().Be(anotherStop ? 0 : 1);
        PrintJob job = await seed.PrintJobs.AsNoTracking().SingleAsync();
        job.Status.Should().Be(anotherStop ? PrintJobStatus.Printing : PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(anotherStop ? 0 : 1);
        PrinterDispatchState lease = await seed.PrinterDispatchStates.AsNoTracking().SingleAsync();
        lease.ActiveJobId.Should().Be(anotherStop ? fixture.JobId : null);
        lease.ActiveDispatchAttemptId.Should().Be(anotherStop ? claim.Attempt.Id : null);
        (await seed.QueueDispatchOutbox.CountAsync(e => e.AggregateId == fixture.JobId &&
            (e.EventType == QueueLifecycleEventWriter.EventTypeJobCompleted ||
             e.EventType == QueueLifecycleEventWriter.EventTypeJobCopyCompleted))).Should().Be(anotherStop ? 0 : 1);
        completion.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_PrusaInfoSave_PreservesActivePrintThroughFinished(bool saveDuringFinished)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        Guid id = fixture.PrinterId;
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(id));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid", "model.gcode")).Should().BeTrue();
        await using AppDbContext callback = CreateContext();
        await using var poller = new PrusaTerminalPolls(seed, id, CreateCompletionService(callback));
        if (!saveDuringFinished)
        {
            poller.EnableInfoUpdate();
        }

        await poller.TickAsync("PRINTING");
        if (saveDuringFinished)
        {
            poller.EnableInfoUpdate();
        }

        await poller.TickAsync("FINISHED");
        (await seed.Printers.AsNoTracking().SingleAsync()).HasMmu.Should().BeTrue();
        PrintJob job = await seed.PrintJobs.AsNoTracking().SingleAsync();
        job.Status.Should().Be(PrintJobStatus.Completed);
        job.CompletedCopies.Should().Be(1);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await seed.QueueDispatchOutbox.CountAsync(e => e.EventType == QueueLifecycleEventWriter.EventTypeJobCompleted)).Should().Be(1);
    }

    private sealed class PrusaTerminalPolls : IAsyncDisposable
    {
        private const System.Reflection.BindingFlags Flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        private readonly Guid _id;
        private readonly Mock<IPrusaLinkClient> _client = new();
        private readonly IHubContext<PrinterHub> _hub = CreateHubContext();
        private readonly ServiceProvider _services;
        private readonly PrusaLinkPollingService _poller;
        private Action? _endTick;
        private int _tick;

        public PrinterStatusCache Cache { get; } = new(NullLogger<PrinterStatusCache>.Instance, Mock.Of<IDiagnosticChannelService>());

        public PrusaTerminalPolls(AppDbContext seed, Guid id, IPrintJobCompletionService completion)
        {
            _id = id;
            var repository = new Mock<IPrintersRepository>();
            repository.Setup(r => r.FindByIdWithToolheadsReadOnlyAsync(id, It.IsAny<CancellationToken>()))
                .Returns(async () => await seed.Printers.AsNoTracking().SingleOrDefaultAsync());
            repository.Setup(r => r.FindByIdAsync(id, It.IsAny<CancellationToken>()))
                .Returns(async () => await seed.Printers.SingleOrDefaultAsync());
            var unit = new Mock<IUnitOfWork>();
            unit.Setup(u => u.Printers).Returns(repository.Object);
            unit.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns<CancellationToken>(ct => seed.SaveChangesAsync(ct));
            _services = new ServiceCollection()
                .AddSingleton(_client.Object)
                .AddSingleton(unit.Object)
                .AddSingleton(completion)
                .AddSingleton(new ManagedSpoolProviderHelper(Mock.Of<Farm.Infrastructure.Services.Spoolman.ISpoolmanStatusCache>(),
                    NullLogger<ManagedSpoolProviderHelper>.Instance))
                .BuildServiceProvider();
            _poller = new PrusaLinkPollingService(_hub, _services.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<PrusaLinkPollingService>.Instance, Cache);
        }

        public void EnableInfoUpdate() =>
            _client.Setup(c => c.GetPrinterInformationAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new PrinterInformation { NozzleDiameter = 0.6, HasMmu = true });

        public void Invalidate()
        {
            _poller.GetType().GetMethod("OnPrinterInvalidated", Flags)!.Invoke(_poller, [_id]);
            _endTick?.Invoke();
        }

        public async Task TickAsync(string? state, string? printingUrl = null, bool offline = false)
        {
            using var end = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            _endTick = end.Cancel;
            _client.Setup(c => c.GetCompositeStatusAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), end.Token))
                .Returns<string, PrinterCredential?, CancellationToken>((url, _, _) =>
                {
                    string? actual = url == printingUrl ? "PRINTING" : state;
                    // Vary progress so even consecutive STOPPED ticks reach the hub callback.
                    return Task.FromResult(new PrusaCompositeStatus(!offline && actual is not null, actual, actual is null ? null : ++_tick,
                        actual is "PRINTING" or "PAUSED" ? "model.gcode" : null, null, null, null));
                });
            Mock.Get(_hub.Clients.Group("test")).Setup(proxy => proxy.SendCoreAsync("printerupdated", It.IsAny<object?[]>(), end.Token))
                .Callback(end.Cancel).Returns(Task.CompletedTask);
            try
            {
                await (Task)_poller.GetType().GetMethod("PollPrinterAsync", Flags)!.Invoke(_poller, [_id, end.Token])!;
            }
            catch (OperationCanceledException) when (end.IsCancellationRequested)
            {
            }
            finally
            {
                _endTick = null;
            }
        }

        public void VerifyPolls(int count) =>
            _client.Verify(c => c.GetCompositeStatusAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(),
                It.IsAny<CancellationToken>()), Times.Exactly(count));

        public async ValueTask DisposeAsync()
        {
            _poller.Dispose();
            await _services.DisposeAsync();
        }
    }

    private sealed class CancellationReceiptInterceptor(
        Func<Task>? abort, bool reject, QueueDispatchAttempt? requiredMarker = null) : DbTransactionInterceptor
    {
        private int _started;
        private int _committing;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            // Insert the receipt between the initial STOPPED read and final locked revalidation.
            if (++_started == 2 && abort is not null)
            {
                await abort();
            }

            return result;
        }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(
            DbTransaction transaction, TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (++_committing == 1 && reject)
            {
                if (requiredMarker is not null)
                {
                    var row = await ((AppDbContext)eventData.Context!).QueueDispatchOutbox.AsNoTracking()
                        .SingleOrDefaultAsync(e => e.EventType == BackendControlCommandConsumerService.ObservationEventType, cancellationToken);
                    if (row is null || BackendControlCommandConsumerService.ReadAbort(row.PayloadJson, requiredMarker)?.CancellationObserved != true)
                    {
                        return result;
                    }
                }

                throw new InvalidOperationException("marker commit rejected");
            }

            return result;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_PrusaStopped_RetainsCancellationOnlyForCurrentEndpoint(bool replaced)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid", "model.gcode")).Should().BeTrue();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("Lost response"));
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(seed), Mock.Of<IBedClearAcknowledgementService>(), seed,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider()));
        (await controller.AbortPrintAsync(fixture.JobId)).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(503);
        Printer printer = await seed.Printers.SingleAsync();
        var observation = PrinterTerminalObservation.FromPoll(printer, "model.gcode", () => true) with { IsCancellation = true };
        var race = new AbortRaceInterceptor
        {
            BeforeOrphanCommit = async () =>
            {
                if (replaced)
                {
                    printer.ServerUrl = "http://replacement.invalid";
                    await seed.SaveChangesAsync();
                }
            },
        };
        await using AppDbContext callback = CreateContext(new OrphanRaceInterceptor(race));
        (await CreateCompletionService(callback).MarkCurrentJobAsFailedAsync(fixture.PrinterId, "STOPPED", observation)).Should().BeFalse();
        race.BeforeOrphanCommit.Should().BeNull();
        QueueDispatchOutbox receipt = await seed.QueueDispatchOutbox.AsNoTracking()
            .SingleAsync(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType);
        receipt.PayloadJson.Contains("\"cancellationObserved\":true", StringComparison.Ordinal).Should().Be(!replaced);
        observation.PollCommitted.Should().Be(!replaced);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(claim.Attempt.Id);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("restored")]
    [InlineData("invalidated")]
    [InlineData("stable")]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_PrusaEndpointChangesBeforeCommit_RequiresCurrentPoll(string scenario)
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true, backend: PrinterBackend.PrusaLink);
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid", "model.gcode")).Should().BeTrue();
        Printer printer = await seed.Printers.SingleAsync();
        bool current = true;
        var observation = PrinterTerminalObservation.FromPoll(printer, "model.gcode", () => current);
        var race = new AbortRaceInterceptor
        {
            BeforeOrphanCommit = async () =>
            {
                current = scenario != "invalidated";
                if (scenario is "replaced" or "restored")
                {
                    string original = printer.ServerUrl;
                    printer.ServerUrl = "http://replacement.invalid";
                    await seed.SaveChangesAsync();
                    if (scenario == "restored")
                    {
                        printer.ServerUrl = original;
                        await seed.SaveChangesAsync();
                    }
                }
            },
        };
        await using AppDbContext callback = CreateContext(new OrphanRaceInterceptor(race));
        bool stable = scenario == "stable";
        (await CreateCompletionService(callback).MarkCurrentJobAsFailedAsync(fixture.PrinterId, "ERROR", observation))
            .Should().Be(stable);
        race.BeforeOrphanCommit.Should().BeNull();
        await callback.SaveChangesAsync();
        (await seed.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(stable ? PrintJobStatus.Failed : PrintJobStatus.Printing);
        (await seed.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(stable ? null : claim.Attempt.Id);
        (await seed.QueueDispatchOutbox.CountAsync(e => e.EventType == DispatchClaimService.EventTypeJobFailed)).Should().Be(stable ? 1 : 0);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_MissingAutoTagDuringPause_AllocatesSequenceBeforePersistingJob()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);
        (await seed.PrintJobs.SingleAsync()).RequiredMaterialType = "PLA";
        await seed.SaveChangesAsync();
        DispatchClaimService claims = CreateClaim(seed, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        (await claims.RecordBackendAcceptedAsync(claim.Attempt!.Id, "uid", "model.gcode")).Should().BeTrue();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var reply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .Returns(reply.Task);
        var controls = CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider());
        var actor = CreateJobQueueController(CreateManagementService(seed), Mock.Of<IBedClearAcknowledgementService>(), seed).User;
        var pause = controls.ExecuteAsync(actor, fixture.PrinterId, BackendControlOperation.Pause, default);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()), Times.Once);
        var settings = new Mock<ISettingsService>();
        settings.Setup(s => s.Get<AutoTaggingSettings>()).Returns(new AutoTaggingSettings());
        var allocator = new Mock<IDbOutboxSequenceAllocator>();
        PrintJobStatus? persistedBeforeAllocation = null;
        allocator.Setup(a => a.AllocateAsync(It.IsAny<AppDbContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (AppDbContext context, CancellationToken token) =>
            {
                persistedBeforeAllocation = (await context.PrintJobs.AsNoTracking().SingleAsync(token)).Status;
                return await new DbOutboxSequenceAllocator().AllocateAsync(context, token);
            });
        await using AppDbContext db = CreateContext();
        var completion = new PrintJobCompletionService(db, CreateHubContext(), NullLogger<PrintJobCompletionService>.Instance,
            autoTagService: new AutoTagService(db, settings.Object, NullLogger<AutoTagService>.Instance), sequenceAllocator: allocator.Object);
        (await completion.MarkCurrentJobAsCompletedAsync(fixture.PrinterId, "complete", new("model.gcode", claim.Attempt.Id)))
            .Should().BeTrue();
        reply.SetResult(BackendControlOutcome.Accepted());
        (await pause).Accepted.Should().BeTrue();
        await using AppDbContext check = CreateContext();
        PrintJob saved = await check.PrintJobs.Include(j => j.Tags).SingleAsync();
        saved.Tags.Should().Contain(t => t.Name == "PLA");
        saved.Status.Should().Be(PrintJobStatus.Completed);
        (await check.QueueDispatchOutbox.CountAsync(e => e.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
        persistedBeforeAllocation.Should().Be(PrintJobStatus.Printing);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_Completion_WritesOrderedOutboxEventInSameTransaction()
    {
        // Arrange: seed, claim, accept
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        long startSeq = await GetMaxOutboxSequenceAsync(fixture.JobId);

        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "bk-1");
        long afterAcceptSeq = await GetMaxOutboxSequenceAsync(fixture.JobId);
        afterAcceptSeq.Should().BeGreaterThan(startSeq, "backend-accepted must advance the outbox sequence");

        // Act: mark job completed
        await using AppDbContext completeCtx = CreateContext();
        bool completed = await CreateCompletionService(completeCtx)
            .MarkCurrentJobAsCompletedAsync(
                fixture.PrinterId,
                "complete",
                new PrinterTerminalObservation(
                    claim.Attempt.BackendFileName,
                    claim.Attempt.Id));
        completed.Should().BeTrue();

        // Assert: completion wrote a new ordered outbox event
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox completionEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId && e.EventType == DispatchClaimService.EventTypeJobCompleted)
            .OrderByDescending(e => e.Sequence)
            .FirstAsync();

        completionEvent.Sequence.Should().BeGreaterThan(afterAcceptSeq,
            "the completion event must have a higher sequence than the backend-accepted event");
        completionEvent.Status.Should().Be(QueueOutboxEventStatus.Pending,
            "lifecycle events are Pending so the publisher can broadcast them via SignalR");
        completionEvent.SchemaVersion.Should().Be(QueueEventSchemaVersions.Current);
        completionEvent.CalibrationAttemptId.Should().Be(
            await verify.PrintJobs
                .Where(job => job.Id == fixture.JobId)
                .Select(job => job.CalibrationAttemptId)
                .SingleAsync());
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_Failure_WritesOutboxEventInSameTransaction()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "bk-2");

        // Act
        await using AppDbContext failCtx = CreateContext();
        bool failed = await CreateCompletionService(failCtx)
            .MarkCurrentJobAsFailedAsync(
                fixture.PrinterId,
                "nozzle clog",
                new PrinterTerminalObservation(
                    claim.Attempt.BackendFileName,
                    claim.Attempt.Id));
        failed.Should().BeTrue();

        // Assert
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox failEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId && e.EventType == DispatchClaimService.EventTypeJobFailed)
            .SingleAsync();

        failEvent.FailureCode.Should().Be("backend_failure");
        failEvent.AttemptOutcome.Should().Be(
            DispatchAttemptOutcome.Accepted.ToString());
        (await verify.QueueDispatchAttempts.SingleAsync(
            attempt => attempt.Id == claim.Attempt!.Id)).Outcome.Should().Be(
                DispatchAttemptOutcome.Accepted);
        (await verify.PrintJobs.SingleAsync(
            job => job.Id == fixture.JobId)).Status.Should().Be(
                PrintJobStatus.Failed);
        failEvent.Status.Should().Be(QueueOutboxEventStatus.Pending);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_KnownFailure_WritesOutboxEventAtomically()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        long seqBeforeFailure = await GetMaxOutboxSequenceAsync(fixture.JobId);

        // Act: simulate known pre-start failure (artifact missing)
        await using AppDbContext failCtx = CreateContext();
        await CreateClaim(failCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .ReleaseClaimOnKnownFailureAsync(claim.Attempt!.Id, "artifact_unavailable", "G-code not found");

        // Assert: known-failure event was written with a higher sequence
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox failEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId && e.EventType == DispatchClaimService.EventTypeKnownFailure)
            .SingleAsync();

        failEvent.Sequence.Should().BeGreaterThan(seqBeforeFailure,
            "the known-failure event must be ordered after the dispatch-started event");
        failEvent.FailureCode.Should().Be("artifact_unavailable");
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_BackendAccepted_WritesOutboxEventAtomically()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        long seqAfterClaim = await GetMaxOutboxSequenceAsync(fixture.JobId);

        // Act: record backend accepted
        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "printer-job-99");

        // Assert
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox acceptEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId && e.EventType == DispatchClaimService.EventTypeBackendAccepted)
            .SingleAsync();

        acceptEvent.Sequence.Should().BeGreaterThan(seqAfterClaim,
            "backend-accepted sequence must be greater than claim sequence");
        acceptEvent.Status.Should().Be(QueueOutboxEventStatus.Pending);

        // Job must be advanced to Printing
        PrintJob job = await verify.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        job.Status.Should().Be(PrintJobStatus.Printing);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvent_UnknownOutcome_WritesOutboxEventWithFailureCode()
    {
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        // Act: record unknown outcome (crash/timeout scenario)
        await using AppDbContext unknownCtx = CreateContext();
        await CreateClaim(unknownCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordUnknownOutcomeAsync(claim.Attempt!.Id, "Connection timed out");

        // Assert: unknown-outcome event was written
        await using AppDbContext verify = CreateContext();
        QueueDispatchOutbox unknownEvent = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId && e.EventType == DispatchClaimService.EventTypeUnknownOutcome)
            .SingleAsync();

        unknownEvent.FailureCode.Should().Be("backend_outcome_unknown");
        unknownEvent.Status.Should().Be(QueueOutboxEventStatus.Pending);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalEvents_FullLifecycle_OutboxSequencesAreStrictlyOrdered()
    {
        // Prove that claim → backend-accepted → completion produces strictly ordered sequences.
        await using AppDbContext seed = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(seed, withAck: true);

        await using AppDbContext claimCtx = CreateContext();
        DispatchClaimResult claim = await CreateClaim(claimCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .AcquireClaimAsync(new DispatchClaimRequest(
                fixture.JobId, fixture.PrinterId, "op", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);

        await using AppDbContext acceptCtx = CreateContext();
        await CreateClaim(acceptCtx, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId))
            .RecordBackendAcceptedAsync(claim.Attempt!.Id, "bk-seq");

        await using AppDbContext completeCtx = CreateContext();
        await CreateCompletionService(completeCtx).MarkCurrentJobAsCompletedAsync(
            fixture.PrinterId,
            "complete",
            new PrinterTerminalObservation(
                claim.Attempt.BackendFileName,
                claim.Attempt.Id));

        // Assert: all three events exist and sequences are strictly increasing
        await using AppDbContext verify = CreateContext();
        List<QueueDispatchOutbox> events = await verify.QueueDispatchOutbox
            .Where(e => e.AggregateId == fixture.JobId)
            .OrderBy(e => e.Sequence)
            .ToListAsync();

        events.Should().HaveCountGreaterThanOrEqualTo(3,
            "claim + backend-accepted + completion must each produce an outbox event");

        List<long> sequences = events.Select(e => e.Sequence).ToList();
        for (int i = 1; i < sequences.Count; i++)
        {
            sequences[i].Should().BeGreaterThan(sequences[i - 1],
                $"outbox event at position {i} (seq={sequences[i]}) must have a higher " +
                $"sequence than the previous (seq={sequences[i - 1]}) — client gap detection requires strict order");
        }
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private async Task<long> GetMaxOutboxSequenceAsync(Guid jobId)
    {
        await using AppDbContext ctx = CreateContext();
        return await ctx.QueueDispatchOutbox
            .Where(e => e.AggregateId == jobId)
            .MaxAsync(e => (long?)e.Sequence) ?? 0L;
    }

    private sealed record Fixture(Guid PrinterId, Guid JobId, Guid GcodeId, string AckKey);

    private async Task<(Fixture Fixture, Guid AttemptId)> SeedTerminalRaceAsync(
        AppDbContext db, string? uid = "race-uid", int copies = 1, PrinterBackend? backend = null)
    {
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true, backend: backend, copies: copies);
        DispatchClaimService claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, fixture.PrinterId, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid attemptId = claim.Attempt!.Id;
        (await claims.RecordBackendAcceptedAsync(attemptId, uid, "race.gcode")).Should().BeTrue();
        return (fixture, attemptId);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_AllowsFreshSecondDispatchAndOneFinalCredit() =>
        CheckSecondDispatchAsync("second-copy");

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_SecondStartWithoutUidLinksActiveOnly() =>
        CheckSecondDispatchAsync(null);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_NoUidTerminalBeforeLinkCountsOnlyOnce() =>
        CheckSecondDispatchAsync(null, "terminal-first");

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_NoUidShortenedUploadTerminalFirstCountsOnlyOnce() =>
        CheckSecondDispatchAsync(null, "shortened");

    [Theory]
    [InlineData("newest-first")]
    [InlineData("oldest-first")]
    [InlineData("intermediate")]
    [InlineData("linked-intermediate")]
    [InlineData("linked-final")]
    [InlineData("callback-wins")]
    [InlineData("final-callback-wins")]
    [InlineData("competing-callback-wins")]
    [InlineData("replay-first")]
    [InlineData("replay-last")]
    [InlineData("uid-replay-first")]
    [InlineData("uid-replay-last")]
    [InlineData("octo-replay-first")]
    [InlineData("octo-replay-last")]
    [InlineData("octo-terminal")]
    [InlineData("octo-linked")]
    [InlineData("octo-callback-wins")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_DeferredPagePreservesBothOccurrences(string order) =>
        CheckSecondDispatchAsync(order switch
        {
            "octo-linked" => "calibration",
            "uid-replay-first" or "uid-replay-last" => "second-copy",
            _ => null,
        }, order);

    [Theory]
    [InlineData("first-harvest")]
    [InlineData("first-harvest-unrelated")]
    [InlineData("before-observation")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_NoObservationCannotIdentifyDelayedRun(string order) =>
        CheckSecondDispatchAsync(null, order);

    [Theory]
    [InlineData("before-observation")]
    [InlineData("first-harvest")]
    [InlineData("stale-printing")]
    [InlineData("stale-paused")]
    [InlineData("claim-second")]
    [InlineData("claim-second-before-observation")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_AcceptedUidSurvivesCallbackBeforeObservation(string order) =>
        CheckSecondDispatchAsync("second-copy", order);

    [Theory]
    [InlineData("uid-preclaim")]
    [InlineData("uid-outside")]
    [InlineData("uid-repoint")]
    [InlineData("octo-uid-ambiguous")]
    [InlineData("octo-uid-confirmed")]
    [InlineData("octo-uid-adhoc")]
    [InlineData("octo-uid-adhoc-active")]
    [InlineData("octo-uid-adhoc-released")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_DelayedUidRequiresUniqueOccurrence(string scenario) =>
        CheckSecondDispatchAsync(scenario.StartsWith("octo-", StringComparison.Ordinal) ? "calibration" : "second-copy", scenario);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_RetiredNeighborCannotHideAmbiguousReports() =>
        CheckSecondDispatchAsync(null, "ambiguous-completion");

    [Theory]
    [InlineData("ready")]
    [InlineData("standby")]
    [InlineData("mixed-ready")]
    [InlineData("mixed-standby")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_IdleReportIsNotAnActiveWitness(string scenario) =>
        CheckSecondDispatchAsync(null, scenario);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_EarlySyncThenAcceptedAbortLeavesNoOccupant() =>
        CheckSecondDispatchAsync("second-copy", "early-sync");

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_EarlySyncNoStartUidThenAbortRejectsStaleOccupant() =>
        CheckSecondDispatchAsync(null, "early-sync");

    [Theory]
    [InlineData("different-key")]
    [InlineData("different-source")]
    [InlineData("ambiguous")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_EarlySyncNoStartUidDoesNotRetireUnprovenReport(string scenario) =>
        CheckSecondDispatchAsync(null, scenario);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_ExactCompletedCopy_PreviousIncidentCannotCancelNextCopy() =>
        CheckSecondDispatchAsync("second-copy", "incident");

    private async Task CheckSecondDispatchAsync(string? secondUid, string? scenario = null)
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, Guid first) = await SeedTerminalRaceAsync(db, "first-copy",
            copies: scenario is "intermediate" or "linked-intermediate" or "callback-wins" ? 3 : 2,
            backend: scenario?.StartsWith("octo-", StringComparison.Ordinal) == true ? PrinterBackend.OctoPrint : null);
        Guid id = fixture.PrinterId;
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var history = new HistoryJob
        {
            JobId = "first-copy",
            Filename = "race.gcode",
            Status = "completed",
            StartTime = await SyncDispatchedCopyAsync(db, fixture, "first-copy", first),
        };
        printers.Setup(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Unknown("Lost response"));
        printers.Setup(p => p.GetStatusDtoAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new PrinterStatusDto(id, true, "idle"));
        printers.Setup(p => p.GetHistoryJobAsync(id, history.JobId, It.IsAny<CancellationToken>())).ReturnsAsync(history);
        db.ChangeTracker.Clear();
        await SeedLegacyControlAsync(CreateManagementService(db, printers.Object), await db.PrintJobs.SingleAsync(), abort: true);
        await ProcessControlCommandsAsync(printers.Object);
        (await db.QueueDispatchOutbox.Where(c => c.EventType == BackendControlCommandConsumerService.EventType)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastAttemptedAtUtc, DateTime.UnixEpoch))).Should().Be(1);
        await ReconcileControlCommandsAsync(printers.Object);
        db.ChangeTracker.Clear();
        PrintJob remaining = await db.PrintJobs.SingleAsync();
        remaining.Status.Should().Be(PrintJobStatus.Queued);
        remaining.CompletedCopies.Should().Be(1);
        await CompleteSecondCopyAsync(db, fixture, first, secondUid, scenario: scenario);
        printers.Verify(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(BackendControlOperation.Pause, false)]
    [InlineData(BackendControlOperation.Resume, false)]
    [InlineData(BackendControlOperation.Cancel, false)]
    [InlineData(BackendControlOperation.Abort, false)]
    [InlineData(BackendControlOperation.EmergencyStop, false)]
    [InlineData(BackendControlOperation.Resume, true)]
    [InlineData(BackendControlOperation.EmergencyStop, true)]
    [InlineData(BackendControlOperation.Resume, null)]
    [InlineData(BackendControlOperation.EmergencyStop, null)]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_DisconnectedNativeOwner_LiveControlRetainsOwnership(BackendControlOperation operation, bool? cancelled) =>
        CheckLiveControlAsync(operation, cancelled, duringStart: false);

    [Theory]
    [InlineData(BackendControlOperation.Resume)]
    [InlineData(BackendControlOperation.EmergencyStop)]
    [InlineData(BackendControlOperation.Abort)]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_DisconnectedOwner_StartAcceptsDuringDirectSend(BackendControlOperation operation) =>
        CheckLiveControlAsync(operation, cancelled: true, duringStart: true);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_DisconnectedOwner_StartAcceptsBeforeRegistration() =>
        CheckLiveControlAsync(BackendControlOperation.Abort, cancelled: true, duringStart: true, beforeRegistration: true);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_DisconnectedOwner_EmergencyStopStartsBeforeRegistration()
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, _) = await SeedTerminalRaceAsync(db);
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        printers.Setup(p => p.EmergencyStopAsync(fixture.PrinterId, It.IsAny<CancellationToken>())).Returns(reply.Task);
        bool started = false;
        var race = new OrphanRaceInterceptor(new AbortRaceInterceptor
        {
            BeforeOrphanCommit = () =>
            {
                started = printers.Invocations.Count == 1 && PrinterDirectControl.HasLiveSender(fixture.PrinterId);
                reply.SetResult(true);
                return Task.CompletedTask;
            },
        });
        var controls = CreateOperatorControls(fixture.PrinterId, printers.Object, new ManualTimeProvider(), race: race);
        var actor = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db).User;
        (await controls.ExecuteAsync(actor, fixture.PrinterId, BackendControlOperation.EmergencyStop, default)).Accepted.Should().BeTrue();
        started.Should().BeTrue();
        printers.Verify(p => p.EmergencyStopAsync(fixture.PrinterId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_DisconnectedOwner_ExpeditedReviewRetainsSenderWarning()
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, Guid first) = await SeedTerminalRaceAsync(db);
        Guid id = fixture.PrinterId;
        db.ChangeTracker.Clear();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        backend.Setup(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .Callback(() => entered.SetResult()).Returns(stop.Task);
        var service = CreateConcreteHistoryPrintersService(db, await db.Printers.SingleAsync(), null, control: backend.Object);
        var clock = new ManualTimeProvider();
        var controls = CreateOperatorControls(id, service, clock);
        var actor = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db).User;
        using var caller = new CancellationTokenSource();
        Task<OperatorControlResult> send = controls.ExecuteAsync(actor, id, BackendControlOperation.Abort, caller.Token, fixture.JobId);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            caller.Cancel();
            (await send.WaitAsync(TimeSpan.FromSeconds(5))).StatusCode.Should().Be(503);
            await using (AppDbContext callback = CreateContext())
            {
                (await CreateCompletionService(callback).MarkCurrentJobAsFailedAsync(
                    id, "cancelled", new("race.gcode") { IsCancellation = true })).Should().BeFalse();
            }

            (await db.Printers.SingleAsync()).BackendPort++;
            await db.SaveChangesAsync();
            await using AppDbContext replica = CreateContext();
            var owner = await replica.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == first);
            var receipts = replica.QueueDispatchOutbox.AsNoTracking()
                .Where(c => c.AttemptId == first && c.EventType == BackendControlCommandConsumerService.ObservationEventType);
            (await receipts.SingleAsync()).LastAttemptedAtUtc.Should().Be(DateTime.UnixEpoch);
            await ReconcileControlCommandsAsync(new Mock<IPrintersService>(MockBehavior.Strict).Object);
            (await receipts.SingleAsync()).FailureCode.Should().Be("manual_control_reconciliation_required");
            PrinterDirectControl.HasLiveSender(id).Should().BeTrue();
            (await BackendControlCommandConsumerService.HasRecentSenderAsync(replica, owner, clock.GetUtcNow().UtcDateTime, default))
                .Should().BeTrue("manual review does not end a live provider call on another host");
        }
        finally
        {
            stop.SetResult(true);
            await send;
        }

        backend.Verify(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()), Times.Once);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (PrinterDirectControl.HasLiveSender(id))
        {
            await Task.Delay(10, deadline.Token);
        }

        // With no process-local entry, the persisted observation alone must fence release.
        await using AppDbContext remote = CreateContext();
        var state = await remote.PrinterDispatchStates.AsNoTracking().SingleAsync();
        var recovery = new DispatchRecoveryService(remote, new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()), clock, NullLogger<DispatchRecoveryService>.Instance);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = first,
            ClaimRevision = (await remote.QueueDispatchAttempts.AsNoTracking().SingleAsync()).Revision,
            PhysicalCheckConfirmed = true,
            OriginalPrinterCheckConfirmed = true,
            SenderIsolationConfirmed = true,
        };
        var denied = await recovery.RecoverAsync(id, "operator", state.Revision, RevisionETag.EncodeQuoted(state.Revision),
            "after-expedited", request, null, default);
        denied.StatusCode.Should().Be(409, denied.BodyJson);
        denied.BodyJson.Should().Contain("rejected_sender_live");
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(first);
        clock.Advance(TimeSpan.FromMinutes(6));
        var settled = await recovery.RecoverAsync(id, "operator", state.Revision, RevisionETag.EncodeQuoted(state.Revision),
            "after-expiry", request, null, default);
        settled.StatusCode.Should().Be(200, settled.BodyJson);
    }

    [Theory]
    [InlineData(AttentionActionKind.Pause)]
    [InlineData(AttentionActionKind.Resume)]
    [InlineData(AttentionActionKind.Cancel)]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_DisconnectedOwner_AttentionActionRetainsOwnership(AttentionActionKind action) =>
        CheckIncidentAsync(action);

    [Theory]
    [InlineData("cancelled")]
    [InlineData("error")]
    [InlineData("cancelled-linked")]
    [InlineData("cancelled-replaced")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_IncidentCancel_MoonrakerCallbackBeforeReply(string terminal) =>
        CheckIncidentAsync(AttentionActionKind.Cancel, terminal);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_UnleasedIncident_PreviousOccurrenceCannotAct() =>
        CheckIncidentAsync(AttentionActionKind.Resume, "unleased");

    private async Task CheckIncidentAsync(AttentionActionKind action, string? scenario = null, Fixture? redispatched = null)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture;
        if (redispatched is not null)
        {
            fixture = redispatched;
        }
        else if (scenario == "unleased")
        {
            fixture = await SeedCalibrationAsync(db, withAck: false);
            var job = await db.PrintJobs.SingleAsync();
            job.Status = PrintJobStatus.Paused;
            job.ActualStartTime = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        else
        {
            (fixture, _) = await SeedTerminalRaceAsync(db);
        }

        db.ChangeTracker.Clear();
        Guid id = fixture.PrinterId;
        var clock = new ManualTimeProvider();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var printer = await db.Printers.SingleAsync();
        var backend = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        var printers = CreateConcreteHistoryPrintersService(db, printer, null, control: backend.Object);
        var setup = action switch
        {
            AttentionActionKind.Pause => backend.Setup(p => p.PauseAsync(printer.BackendUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>())),
            AttentionActionKind.Resume => backend.Setup(p => p.ResumeAsync(printer.BackendUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>())),
            _ => backend.Setup(p => p.CancelAsync(printer.BackendUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>())),
        };
        setup.Callback(() => entered.TrySetResult()).Returns(reply.Task);
        var queue = new Mock<IQueueDataService>(MockBehavior.Strict);
        var current = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
        queue.Setup(q => q.GetPrintJobByIdAsync(fixture.JobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(current);
        DateTime occurrence = redispatched is null
            ? current.ActualStartTime!.Value
            : await db.QueueDispatchAttempts.Where(a => a.PrintJobId == fixture.JobId)
                .OrderByDescending(a => a.AttemptNumber).Select(a => a.ClaimedAtUtc).FirstAsync();
        Guid incidentId = Guid.NewGuid();
        var item = new AttentionItemDto($"failure:{incidentId}", AttentionKind.Failure, AttentionSeverity.Critical, id, "printer", "title",
            "detail", occurrence.AddSeconds(1), [new AttentionActionDto(action, action.ToString(), true)], JobId: fixture.JobId);
        var source = new Mock<IAttentionSource>();
        source.Setup(s => s.GetItemsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([item]);
        var broadcaster = new Mock<IAttentionBroadcaster>();
        var incidents = new Mock<IFailureDetectionIncidentHistoryService>();
        incidents.Setup(s => s.MarkResolvedAsync(incidentId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using var services = new ServiceCollection()
            .AddSingleton(CreateOperatorControls(id, printers, clock))
            .AddSingleton(broadcaster.Object)
            .AddSingleton(incidents.Object)
            .AddSingleton(source.Object)
            .AddSingleton(Mock.Of<IAttentionSnoozeRepository>())
            .AddSingleton<IPrintersService>(printers)
            .AddSingleton(Mock.Of<IMaintenanceAlertService>())
            .AddSingleton(queue.Object)
            .AddSingleton<ILogger<AttentionService>>(NullLogger<AttentionService>.Instance)
            .AddSingleton<TimeProvider>(clock)
            .AddScoped<AttentionService>().BuildServiceProvider();
        await using var scope = services.CreateAsyncScope();
        var attention = scope.ServiceProvider.GetRequiredService<AttentionService>();
        if (scenario is "incident" or "unleased")
        {
            var feedHistory = new Mock<IFailureDetectionIncidentHistoryService>(MockBehavior.Strict);
            feedHistory.Setup(h => h.GetRecentAsync(null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(
                [
                    new FailureDetectionDto { Id = Guid.NewGuid(), JobId = fixture.JobId, PrinterId = id, DetectedAt = occurrence.AddSeconds(-1) },
                    new FailureDetectionDto { Id = incidentId, JobId = fixture.JobId, PrinterId = id, DetectedAt = item.OccurredAt },
                ]);
            var feedContexts = new Mock<IDbContextFactory<AppDbContext>>();
            feedContexts.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => CreateContext());
            var feed = new FailureAttentionSource(feedHistory.Object, feedContexts.Object, TimeProvider.System);
            var cards = await feed.GetItemsAsync(default);
            cards.Should().ContainSingle().Which.Id.Should().Be(item.Id);
            (await feed.GetItemsWithOriginAsync(default)).Items.Should().ContainSingle().Which.Id.Should().Be(item.Id);
            reply.SetResult(true);
            if (redispatched is not null)
            {
                item.OccurredAt.Should().BeBefore(current.ActualStartTime!.Value);
            }

            var stale = item with { OccurredAt = occurrence.AddSeconds(-1) };
            source.Setup(s => s.GetItemsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([stale]);
            (await attention.ExecuteActionAsync(CalibrationOwnerId, "operator", false, stale.Id, action))
                .Outcome.Should().Be(AttentionActionOutcome.Conflict);
            backend.VerifyNoOtherCalls();
            incidents.VerifyNoOtherCalls();
            broadcaster.VerifyNoOtherCalls();
            source.Setup(s => s.GetItemsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([item]);
            (await attention.ExecuteActionAsync(CalibrationOwnerId, "operator", false, item.Id, action))
                .Outcome.Should().Be(AttentionActionOutcome.Ok);
            backend.Invocations.Should().ContainSingle();
            incidents.Verify(s => s.MarkResolvedAsync(incidentId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
            broadcaster.Verify(s => s.NotifyChangedAsync(It.IsAny<AttentionChangedPayload>(), It.IsAny<CancellationToken>()), Times.Once);
            return;
        }

        Guid first = (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync()).Id;
        var send = attention.ExecuteActionAsync(CalibrationOwnerId, "operator", false, item.Id, action);
        if (scenario is "cancelled" or "error" or "cancelled-linked" or "cancelled-replaced")
        {
            try
            {
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                if (scenario == "cancelled-linked")
                {
                    await SyncDispatchedCopyAsync(db, fixture, "race-uid", first);
                    (await db.PrintJobs.AsNoTracking().SingleAsync()).ActualStartTime.Should().NotBe(current.ActualStartTime);
                }

                await using var provider = new ServiceCollection()
                    .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
                    .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
                    .BuildServiceProvider();
                var http = new Mock<IHttpClientFactory>();
                http.Setup(f => f.CreateClient(It.IsAny<string>()))
                    .Returns(() => new HttpClient(new HistoryAuthorityHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound))));
                using var subscription = new MoonrakerSubscriptionService(CreateHubContext(), provider.GetRequiredService<IServiceScopeFactory>(),
                    NullLogger<MoonrakerSubscriptionService>.Instance, http.Object, Mock.Of<IPrinterStatusCacheWriter>());
                foreach (string stateName in new[] { "printing", "printing", scenario == "error" ? "error" : "cancelled" })
                {
                    await subscription.ProcessStatusUpdateAsync(
                        JsonSerializer.SerializeToElement(new { print_stats = new { state = stateName, filename = "race.gcode" } }),
                        id, "http://printer.invalid", null, null, null, null, default);
                }

                (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Failed);
                if (scenario == "cancelled-replaced")
                {
                    db.PrintJobs.Add(new PrintJob
                    {
                        Id = Guid.NewGuid(),
                        Name = current.Name,
                        AssignedPrinterId = id,
                        Status = PrintJobStatus.Printing,
                        ActualStartTime = DateTime.UtcNow,
                    });
                    await db.SaveChangesAsync();
                }
            }
            finally
            {
                reply.SetResult(true);
            }

            bool cancelled = scenario is "cancelled" or "cancelled-linked";
            (await send).Outcome.Should().Be(cancelled ? AttentionActionOutcome.Ok : AttentionActionOutcome.Conflict);
            backend.Invocations.Should().ContainSingle();
            incidents.Verify(s => s.MarkResolvedAsync(incidentId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()),
                cancelled ? Times.Once() : Times.Never());
            broadcaster.Verify(s => s.NotifyChangedAsync(It.IsAny<AttentionChangedPayload>(), It.IsAny<CancellationToken>()),
                cancelled ? Times.Once() : Times.Never());
            return;
        }

        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            (await db.Printers.SingleAsync()).BackendPort++;
            await db.SaveChangesAsync();
            await using AppDbContext replica = CreateContext();
            var owner = await replica.QueueDispatchAttempts.AsNoTracking().SingleAsync();
            var state = await replica.PrinterDispatchStates.AsNoTracking().SingleAsync();
            var recovery = new DispatchRecoveryService(replica, new DbOutboxSequenceAllocator(),
                Options.Create(new DispatchEscalationOptions()), clock, NullLogger<DispatchRecoveryService>.Instance);
            var request = new DispatchRecoveryRequest
            {
                DispatchAttemptId = first,
                ClaimRevision = owner.Revision,
                PhysicalCheckConfirmed = true,
                OriginalPrinterCheckConfirmed = true,
                SenderIsolationConfirmed = true,
            };
            var result = await recovery.RecoverAsync(id, "operator", state.Revision, RevisionETag.EncodeQuoted(state.Revision),
                "during-attention", request, null, default);
            result.StatusCode.Should().Be(409, result.BodyJson);
            result.BodyJson.Should().Contain("rejected_sender_live");
            PrinterDirectControl.HasLiveSender(id).Should().BeTrue();
            (await BackendControlCommandConsumerService.HasRecentSenderAsync(replica, owner, clock.GetUtcNow().UtcDateTime, default))
                .Should().BeTrue();
        }
        finally
        {
            reply.SetResult(true);
            (await send).Outcome.Should().Be(AttentionActionOutcome.Conflict);
        }

        (await attention.ExecuteActionAsync(CalibrationOwnerId, "operator", false, item.Id, action))
            .Outcome.Should().Be(AttentionActionOutcome.Conflict);
        broadcaster.VerifyNoOtherCalls();
        incidents.VerifyNoOtherCalls();
        backend.VerifyAll();
        backend.Invocations.Should().ContainSingle();
        PrinterDirectControl.HasLiveSender(id).Should().BeFalse();
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(first);

        (await db.Printers.SingleAsync()).BackendPort--;
        await db.SaveChangesAsync();
        var accepted = await attention.ExecuteActionAsync(CalibrationOwnerId, "operator", false, item.Id, action);
        accepted.Outcome.Should().Be(AttentionActionOutcome.Ok, accepted.Reason);
        backend.Invocations.Should().HaveCount(2);
        incidents.Verify(s => s.MarkResolvedAsync(incidentId, It.IsAny<DateTime>(), It.IsAny<CancellationToken>()), Times.Once);
        broadcaster.Verify(s => s.NotifyChangedAsync(
            It.Is<AttentionChangedPayload>(p => p.ItemId == item.Id && p.ChangeKind == AttentionChangeKind.Resolved),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_UnleasedIncident_ChangeDuringLookupDoesNotSend(bool repoint)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false);
        PrintJob job = await db.PrintJobs.SingleAsync();
        job.Status = PrintJobStatus.Printing;
        job.ActualStartTime = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var printer = await db.Printers.SingleAsync();
        var backend = new Mock<ISupportsControlOperations>();
        var repository = new Mock<IPrintersRepository>(MockBehavior.Strict);
        repository.Setup(r => r.FindByIdAsync(fixture.PrinterId, It.IsAny<CancellationToken>())).Returns(async () =>
        {
            if (repoint)
            {
                printer.BackendPort++;
            }
            else
            {
                job.AssignedPrinterId = null;
            }

            await db.SaveChangesAsync();
            return printer;
        });
        var printers = CreateConcreteHistoryPrintersService(db, printer, null, repository.Object, backend.Object);
        var controls = CreateOperatorControls(fixture.PrinterId, printers, new ManualTimeProvider());
        var result = await controls.ExecuteIncidentAsync(fixture.PrinterId, await db.PrintJobs.AsNoTracking().SingleAsync(), DateTime.UtcNow,
            BackendControlOperation.Pause, "operator", default);
        repository.VerifyAll();
        backend.VerifyNoOtherCalls();
        result.Should().BeNull();
    }

    [Theory]
    [InlineData("moved")]
    [InlineData("replaced")]
    [InlineData("cancelled")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_UnleasedIncident_RechecksJobAfterProviderReply(string change)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: false);
        PrintJob job = await db.PrintJobs.SingleAsync();
        job.Status = PrintJobStatus.Printing;
        job.ActualStartTime = DateTime.UtcNow;
        await db.SaveChangesAsync();
        var backend = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        var printer = await db.Printers.SingleAsync();
        var printers = CreateConcreteHistoryPrintersService(db, printer, null, control: backend.Object);
        var controls = CreateOperatorControls(fixture.PrinterId, printers, new ManualTimeProvider());
        var operation = change == "cancelled" ? BackendControlOperation.Cancel : BackendControlOperation.Resume;
        var snapshot = await db.PrintJobs.AsNoTracking().SingleAsync();
        async Task<bool> SendAsync()
        {
            if (change == "moved")
            {
                job.AssignedPrinterId = null;
            }
            else
            {
                job.Status = PrintJobStatus.Cancelled;
                if (change == "replaced")
                {
                    db.PrintJobs.Add(new PrintJob
                    {
                        Id = Guid.NewGuid(),
                        Name = job.Name,
                        AssignedPrinterId = fixture.PrinterId,
                        Status = PrintJobStatus.Printing,
                        ActualStartTime = DateTime.UtcNow,
                    });
                }
            }

            await db.SaveChangesAsync();
            return true;
        }

        var setup = change == "cancelled"
            ? backend.Setup(b => b.CancelAsync(printer.BackendUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            : backend.Setup(b => b.ResumeAsync(printer.BackendUrl, It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()));
        setup.Returns(SendAsync);
        var result = await controls.ExecuteIncidentAsync(fixture.PrinterId, snapshot, DateTime.UtcNow, operation, "operator", default);
        result.Should().Be(change == "cancelled" ? true : null);
        (await controls.ExecuteIncidentAsync(fixture.PrinterId, snapshot, DateTime.UtcNow, operation, "operator", default)).Should().BeNull();
        backend.Invocations.Should().ContainSingle();
    }

    private async Task CheckLiveControlAsync(
        BackendControlOperation operation, bool? cancelled, bool duringStart, bool beforeRegistration = false)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true);
        Guid id = fixture.PrinterId;
        var claims = CreateClaim(db, DispatchTestDoubles.OnlineIdleReader(id));
        var claim = await claims.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId, id, "operator-1", "Manual", fixture.AckKey, null, null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        Guid first = claim.Attempt!.Id;
        if (!duringStart)
        {
            (await claims.RecordBackendAcceptedAsync(first, null, "race.gcode")).Should().BeTrue();
        }

        db.ChangeTracker.Clear();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var backend = new Mock<ISupportsControlOperations>(MockBehavior.Strict);
        IPrintersService service = printers.Object;
        bool boundAbort = duringStart && operation == BackendControlOperation.Abort;
        if (boundAbort)
        {
            backend.Setup(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
                .Callback(() => entered.SetResult()).Returns(stop.Task);
            service = CreateConcreteHistoryPrintersService(db, await db.Printers.SingleAsync(), null, control: backend.Object);
        }
        else if (operation == BackendControlOperation.EmergencyStop)
        {
            printers.Setup(p => p.EmergencyStopAsync(id, It.IsAny<CancellationToken>()))
                .Callback(() => entered.SetResult()).Returns(stop.Task);
        }
        else
        {
            printers.Setup(p => p.ExecuteControlAsync(id, operation, It.IsAny<CancellationToken>()))
                .Callback(() => entered.SetResult()).Returns(control.Task);
        }

        var actor = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db).User;
        var clock = new ManualTimeProvider();
        async Task AcceptStartAsync()
        {
            (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Starting);
            (await claims.RecordBackendAcceptedAsync(first, "started", "race.gcode")).Should().BeTrue();
            db.ChangeTracker.Clear();
        }

        // The first transaction starts after target selection and before observation.
        var race = beforeRegistration ? new OrphanRaceInterceptor(new AbortRaceInterceptor { BeforeOrphanCommit = AcceptStartAsync }) : null;
        var controls = CreateOperatorControls(id, service, clock, race: race);
        var recovery = new DispatchRecoveryService(db, new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()), clock, NullLogger<DispatchRecoveryService>.Instance);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = first,
            PhysicalCheckConfirmed = true,
            OriginalPrinterCheckConfirmed = true,
            SenderIsolationConfirmed = true,
        };
        long revision;
        using var caller = new CancellationTokenSource();
        Task<OperatorControlResult> send = controls.ExecuteAsync(actor, id, operation, caller.Token, fixture.JobId);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (duringStart && !beforeRegistration)
            {
                await AcceptStartAsync();
            }

            revision = (await db.PrinterDispatchStates.SingleAsync()).Revision;
            (await db.Printers.SingleAsync()).BackendPort++;
            await db.SaveChangesAsync();
            await using AppDbContext replica = CreateContext();
            var owner = await replica.QueueDispatchAttempts.AsNoTracking().SingleAsync();
            bool visible = await BackendControlCommandConsumerService.HasRecentSenderAsync(
                replica, owner, clock.GetUtcNow().UtcDateTime, default);
            if (cancelled != false)
            {
                if (cancelled == true)
                {
                    caller.Cancel();
                }
                else
                {
                    clock.Advance(TimeSpan.FromSeconds(21));
                }

                (await send.WaitAsync(TimeSpan.FromSeconds(5))).StatusCode.Should().Be(503);
                bool interrupted = await BackendControlCommandConsumerService.HasRecentSenderAsync(
                    replica, owner, clock.GetUtcNow().UtcDateTime, default);
                (visible, interrupted).Should().Be((true, true), "another host must see both the live and interrupted send");
                clock.Advance(TimeSpan.FromMinutes(6));
                (await BackendControlCommandConsumerService.HasRecentSenderAsync(replica, owner, clock.GetUtcNow().UtcDateTime, default))
                    .Should().BeFalse("an expired registration alone cannot prove a live sender");
            }

            visible.Should().BeTrue();
            var marker = await replica.QueueDispatchOutbox.SingleAsync(c => c.AttemptId == first &&
                c.EventType == BackendControlCommandConsumerService.ObservationEventType);
            marker.JobStatus.Should().Be(duringStart && !beforeRegistration ? "Starting" : "Printing");
            marker.FailureCode.Should().Be(boundAbort && !beforeRegistration ? "observation_superseded" : "direct_control_in_flight");
            BackendControlCommandConsumerService.CanSupplyTerminalIntent(marker).Should().BeFalse();
            DispatchRecoveryResult offered = await recovery.GetReconciliationAsync(id, true, default);
            using var body = JsonDocument.Parse(offered.BodyJson);
            request.ClaimRevision = body.RootElement.GetProperty("claimRevision").GetInt64();
            var denied = await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "live", request, null, default);
            denied.StatusCode.Should().Be(409, denied.BodyJson);
            denied.BodyJson.Should().Contain("rejected_sender_live");
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(first);
        }
        finally
        {
            stop.SetResult(true);
            control.SetResult(BackendControlOutcome.Accepted());
            (await send).Accepted.Should().Be(cancelled == false);
        }

        printers.VerifyAll();
        printers.VerifyNoOtherCalls();
        backend.Verify(c => c.CancelAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()),
            boundAbort ? Times.Once() : Times.Never());
        backend.VerifyNoOtherCalls();
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(first);
        (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (PrinterDirectControl.HasLiveSender(id))
        {
            await Task.Delay(10, deadline.Token);
        }

        db.ChangeTracker.Clear();
        var recovered = await recovery.RecoverAsync(id, "operator-1", revision, RevisionETag.EncodeQuoted(revision),
            "settled", request, null, default);
        recovered.StatusCode.Should().Be(200, recovered.BodyJson);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_DisconnectedExternalOwner_ReservesFreePositionAndReplaysOnce() =>
        CheckExternalQueueCollisionAsync(directAbort: false);

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_DirectExternalOwner_RequeuesBesideOccupiedPosition() =>
        CheckExternalQueueCollisionAsync(directAbort: true);

    private async Task CheckExternalQueueCollisionAsync(bool directAbort)
    {
        await using AppDbContext db = CreateContext();
        Guid id = (await SeedCalibrationArtifactOnlyAsync(db)).PrinterId;
        (await CreateCompletionService(db).EnsureExternalPrintJobExistsAsync(id, "external.gcode")).Should().BeTrue();
        PrintJob external = await db.PrintJobs.SingleAsync();
        external.QueuePosition.Should().Be(0);
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        var actor = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db).User;
        (await CreateOperatorControls(id, printers.Object, TimeProvider.System)
            .ExecuteAsync(actor, id, BackendControlOperation.Pause, default)).Accepted.Should().BeTrue();
        db.ChangeTracker.Clear();
        if (!directAbort)
        {
            (await db.Printers.SingleAsync()).BackendPort++;
        }

        var queued = new PrintJob { Id = Guid.NewGuid(), AssignedPrinterId = id, Status = PrintJobStatus.Queued, QueuePosition = 0 };
        db.PrintJobs.Add(queued);
        await db.SaveChangesAsync();
        if (directAbort)
        {
            printers.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            (await CreateOperatorControls(id, printers.Object, TimeProvider.System)
                .ExecuteAsync(actor, id, BackendControlOperation.Abort, default)).Accepted.Should().BeTrue();
            db.ChangeTracker.Clear();
            PrintJob aborted = await db.PrintJobs.SingleAsync(j => j.Id == external.Id);
            aborted.QueuePosition.Should().BePositive();
            aborted.Status.Should().Be(PrintJobStatus.Queued);
            (await db.PrintJobs.SingleAsync(j => j.Id == queued.Id)).QueuePosition.Should().Be(0);
            (await db.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
            printers.VerifyAll();
            printers.VerifyNoOtherCalls();
            return;
        }

        var recovery = new DispatchRecoveryService(db, new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()), TimeProvider.System, NullLogger<DispatchRecoveryService>.Instance);
        DispatchRecoveryResult offered = await recovery.GetReconciliationAsync(id, true, default);
        using var body = JsonDocument.Parse(offered.BodyJson);
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = body.RootElement.GetProperty("dispatchAttemptId").GetGuid(),
            ClaimRevision = body.RootElement.GetProperty("claimRevision").GetInt64(),
            PhysicalCheckConfirmed = true,
            OriginalPrinterCheckConfirmed = true,
            SenderIsolationConfirmed = true,
        };
        long revision = (await db.PrinterDispatchStates.SingleAsync()).Revision;
        async Task<DispatchRecoveryResult> RecoverAsync() =>
            await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "external", request, null, default);
        var result = await RecoverAsync();
        result.StatusCode.Should().Be(200, result.BodyJson);
        (await RecoverAsync()).Should().Be(result);
        db.ChangeTracker.Clear();
        (await db.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        PrintJob recovered = await db.PrintJobs.SingleAsync(j => j.Id == external.Id);
        recovered.Status.Should().Be(PrintJobStatus.Queued);
        recovered.QueuePosition.Should().BePositive();
        recovered.BlockedReasonCode.Should().Be(JobBlockedReasonCode.OperatorRecoveryRequired);
        (await db.PrintJobs.SingleAsync(j => j.Id == queued.Id)).QueuePosition.Should().Be(0);
        var journal = await db.DispatchRecoveryJournalEntries.SingleAsync();
        journal.Transition.Should().Be("accepted");
        var audit = await recovery.GetAuditAsync(id, journal.Id, default);
        audit!.OriginalPrinterCheckConfirmed.Should().BeTrue();
        audit.CompletedPrintConfirmed.Should().BeFalse();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_DisconnectedNativeOwner_ReplacementCannotOverwriteConfirmedCopy(int copies)
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, Guid first) = await SeedTerminalRaceAsync(db, null, copies);
        Guid id = fixture.PrinterId;
        db.ChangeTracker.Clear();
        PrintJob job = await db.PrintJobs.SingleAsync();
        job.ExternalJobId.Should().BeNull();
        job.SourcePrinterId.Should().BeNull();
        job.WasSeededFromHistory.Should().BeFalse();
        if (copies > 1)
        {
            await SyncDispatchedCopyAsync(db, fixture, "linked-first", first);
            db.ChangeTracker.Clear();
            job = await db.PrintJobs.SingleAsync();
        }

        long start = new DateTimeOffset(DateTime.SpecifyKind(job.ActualStartTime!.Value, DateTimeKind.Utc)).ToUnixTimeSeconds();
        Printer replacementPrinter = await db.Printers.SingleAsync();
        replacementPrinter.BackendPort++;
        replacementPrinter.Name = "Replacement";
        await db.SaveChangesAsync();
        var recovery = new DispatchRecoveryService(db, new DbOutboxSequenceAllocator(),
            Options.Create(new DispatchEscalationOptions()), TimeProvider.System, NullLogger<DispatchRecoveryService>.Instance);
        DispatchRecoveryResult offered = await recovery.GetReconciliationAsync(id, true, default);
        using var body = JsonDocument.Parse(offered.BodyJson);
        body.RootElement.GetProperty("canMarkFinished").GetBoolean().Should().BeTrue();
        body.RootElement.GetProperty("hasIndeterminateClaim").GetBoolean().Should().BeFalse();
        body.RootElement.GetProperty("requiresOriginalPrinterCheck").GetBoolean().Should().BeTrue();
        var request = new DispatchRecoveryRequest
        {
            DispatchAttemptId = first,
            ClaimRevision = body.RootElement.GetProperty("claimRevision").GetInt64(),
            PhysicalCheckConfirmed = true,
            SenderIsolationConfirmed = true,
            CompletedPrintConfirmed = true,
        };
        long revision = (await db.PrinterDispatchStates.SingleAsync()).Revision;
        var denied = await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "old-dialog", request, null, default);
        denied.StatusCode.Should().Be(409, denied.BodyJson);
        denied.BodyJson.Should().Contain("rejected_original_printer_check_required");
        (await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "old-dialog", request, null, default))
            .Should().Be(denied);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(first);
        (await db.PrintJobs.AsNoTracking().SingleAsync()).CompletedCopies.Should().Be(0);
        request.OriginalPrinterCheckConfirmed = true;
        var reused = await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "old-dialog", request, null, default);
        reused.StatusCode.Should().Be(409);
        reused.BodyJson.Should().Contain("idempotency_key_reused");
        request.SenderIsolationConfirmed = false;
        var live = await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "not-isolated", request, null, default);
        live.StatusCode.Should().Be(409);
        live.BodyJson.Should().Contain("rejected_sender_isolation_required");
        request.SenderIsolationConfirmed = true;
        var result = await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "confirm-first", request, null, default);
        result.StatusCode.Should().Be(200, result.BodyJson);
        (await recovery.RecoverAsync(id, "operator-1", revision, offered.ETag!, "confirm-first", request, null, default))
            .Should().Be(result);
        var journal = await db.DispatchRecoveryJournalEntries.SingleAsync(j => j.Transition == "accepted");
        var audit = await recovery.GetAuditAsync(id, journal.Id, default);
        audit!.OriginalPrinterCheckConfirmed.Should().BeTrue();
        audit.CompletedPrintConfirmed.Should().BeTrue();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var replacement = new HistoryJob
        {
            JobId = "different-print",
            Filename = job.Name!,
            Status = "failed",
            StartTime = start + 60,
            EndTime = start + 120,
        };
        printers.Setup(p => p.GetHistoryListAsync(id, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [replacement] });
        await using AppDbContext sync = CreateContext();
        await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
        printers.VerifyAll();
        db.ChangeTracker.Clear();
        PrintJob confirmed = await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        confirmed.Status.Should().Be(copies == 1 ? PrintJobStatus.Completed : PrintJobStatus.Queued);
        confirmed.CompletedCopies.Should().Be(1);
        confirmed.ExternalJobId.Should().BeNull();
        confirmed.SourcePrinterId.Should().BeNull();
        PrintJob imported = await db.PrintJobs.SingleAsync(j => j.ExternalJobId == replacement.JobId);
        imported.Id.Should().NotBe(confirmed.Id);
        imported.Status.Should().Be(PrintJobStatus.Failed);
        if (copies == 1)
        {
            confirmed.ActualStartTime.Should().Be(job.ActualStartTime);
            (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
        }
        else
        {
            var retired = await db.JobStateHistories.SingleAsync(t => t.RetiredPrinterId == id);
            retired.RetiredBackendJobId.Should().Be("linked-first");
            retired.RetiredEndpointHash.Should().Be((await db.QueueDispatchAttempts.SingleAsync()).PrinterEndpointHashAtClaim);
            confirmed.BlockedReasonCode.Should().Be(JobBlockedReasonCode.OperatorRecoveryRequired);
            (await recovery.ClearRecoveryBlockAsync(confirmed.Id, "operator-1", confirmed.Revision, default)).StatusCode.Should().Be(200);
            db.ChangeTracker.Clear();
            await CompleteSecondCopyAsync(db, fixture, first, "second-copy", replacement);
        }
    }

    private async Task CompleteSecondCopyAsync(
        AppDbContext db, Fixture fixture, Guid first, string? secondUid, HistoryJob? replacement = null, string? scenario = null)
    {
        Guid id = fixture.PrinterId;
        PrintJob remaining = await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
        if (scenario == "shortened")
        {
            (await db.GcodeFiles.SingleAsync(g => g.Id == fixture.GcodeId)).Name = new string('x', 242) + ".gcode";
            await db.SaveChangesAsync();
        }

        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync();
        state.LastBedClearInvalidationAtUtc.Should().NotBeNull();
        var reader = DispatchTestDoubles.OnlineIdleReader(id);
        var ack = new BedClearAcknowledgementService(db, new DbOutboxSequenceAllocator(), reader,
            NullLogger<BedClearAcknowledgementService>.Instance, DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());
        var granted = await ack.AcknowledgeAsync(new AcknowledgeBedClearRequest(remaining.Id, id, "operator-1",
            "second-ack", state.RowVersion, (await db.Printers.SingleAsync()).ConfigurationRevision, remaining.RowVersion));
        granted.Outcome.Should().Be(BedClearAckOutcome.Accepted, granted.ErrorDetail);
        db.ChangeTracker.Clear();
        DispatchClaimService claims = CreateClaim(db, reader);
        var second = await claims.AcquireClaimAsync(new DispatchClaimRequest(fixture.JobId, id, "operator-1", "Manual", "second-ack", null, null));
        second.Success.Should().BeTrue(second.ErrorDetail);
        second.Attempt!.Id.Should().NotBe(first);
        long secondStart = new DateTimeOffset(DateTime.SpecifyKind(second.Attempt.ClaimedAtUtc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        bool idleOnly = scenario is "ready" or "standby";
        bool mixedIdle = scenario is "mixed-ready" or "mixed-standby";
        bool earlySync = idleOnly || mixedIdle || scenario is "early-sync" or "different-key" or "different-source" or "ambiguous";
        bool octo = scenario?.StartsWith("octo-", StringComparison.Ordinal) == true;
        bool replay = scenario?.Contains("replay-", StringComparison.Ordinal) == true;
        bool competing = replay || scenario == "competing-callback-wins";
        bool callbackWins = competing || scenario is "callback-wins" or "final-callback-wins" or "octo-callback-wins";
        bool terminalFirst = callbackWins || scenario is "terminal-first" or "shortened" or "oldest-first" or "newest-first" or "intermediate" or "octo-terminal";
        string uploaded = scenario == "shortened" ? second.Attempt.BackendFileName! : "race.gcode";
        if (scenario == "shortened")
        {
            uploaded.Should().HaveLength(240);
        }

        var early = new HistoryJob
        {
            JobId = scenario switch
            {
                "shortened" => uploaded,
                _ when octo => remaining.Name!,
                "linked-intermediate" or "linked-final" => "second-copy",
                _ => secondUid ?? "unlinked-second-copy",
            },
            Filename = scenario == "shortened" ? uploaded : remaining.Name!,
            Status = earlySync ? "in_progress" : "completed",
            StartTime = secondStart + 2,
            EndTime = earlySync ? null : secondStart + 22,
        };
        HistoryJob[] page = [early];
        if (idleOnly || mixedIdle)
        {
            var idle = new HistoryJob
            {
                JobId = "idle",
                Filename = early.Filename,
                Status = scenario!.Replace("mixed-", string.Empty, StringComparison.Ordinal),
                StartTime = secondStart + 1,
            };
            page = idleOnly ? [idle] : [idle, early];
        }

        async Task SyncEarlyAsync(params IInterceptor[] interceptors)
        {
            var provider = new Mock<IPrintersService>(MockBehavior.Strict);
            provider.Setup(p => p.GetHistoryListAsync(id, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
                It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HistoryListResponse { Count = page.Length, Jobs = page });
            await using var sync = CreateContext(interceptors);
            var worker = CreateManagementService(sync, provider.Object);
            if (scenario != "claim-second-before-observation")
            {
                await worker.SyncActiveExternalJobsFromPrintersAsync();
            }

            await worker.SeedHistoryFromPrintersAsync();
            provider.VerifyAll();
        }

        if (earlySync)
        {
            if (!await db.PrinterServiceStates.AnyAsync())
            {
                db.PrinterServiceStates.Add(new PrinterServiceState { PrinterId = id });
                await db.SaveChangesAsync();
            }

            var previousWatermark = (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc;
            await SyncEarlyAsync();
            (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Starting);
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().Be(previousWatermark);
            (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == second.Attempt.Id)).BackendJobId.Should().BeNull();
            var receipts = await db.QueueDispatchOutbox.AsNoTracking().Where(e =>
                e.EventType == BackendControlCommandConsumerService.HistoryObservationEventType).ToListAsync();
            if (idleOnly)
            {
                receipts.Should().BeEmpty();
            }
            else
            {
                receipts.Should().ContainSingle().Which.Status.Should().Be(QueueOutboxEventStatus.Published);
            }

            if (scenario == "ambiguous")
            {
                early.JobId = "competing-key";
                await SyncEarlyAsync();
                early.JobId = "unlinked-second-copy";
            }
        }

        (await claims.RecordBackendAcceptedAsync(second.Attempt.Id, secondUid, uploaded)).Should().BeTrue();
        db.ChangeTracker.Clear();
        if (earlySync)
        {
            var controls = new Mock<IPrintersService>(MockBehavior.Strict);
            controls.Setup(p => p.ExecuteControlAsync(id, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
                .ReturnsAsync(BackendControlOutcome.Accepted());
            var actor = CreateJobQueueController(CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db).User;
            var clock = new ManualTimeProvider();
            clock.Advance(DateTimeOffset.FromUnixTimeSeconds(secondStart + 5) - clock.GetUtcNow());
            await using ServiceProvider services = new ServiceCollection()
                .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString))
                .BuildServiceProvider();
            var retentionClock = new ManualTimeProvider();
            retentionClock.Advance(clock.GetUtcNow().AddDays(20) - retentionClock.GetUtcNow());
            using var pruner = new QueueRetentionPruneService(services.GetRequiredService<IServiceScopeFactory>(),
                Options.Create(new QueueRetentionSettings()), NullLogger<QueueRetentionPruneService>.Instance, retentionClock);
            await pruner.RunOnceAsync(default);
            (await db.QueueDispatchOutbox.CountAsync(e => e.EventType == BackendControlCommandConsumerService.HistoryObservationEventType))
                .Should().Be(idleOnly ? 0 : scenario == "ambiguous" ? 2 : 1);
            (await CreateOperatorControls(id, controls.Object, clock)
                .ExecuteAsync(actor, id, BackendControlOperation.Abort, default)).Accepted.Should().BeTrue();
            controls.Invocations.Should().ContainSingle();
            await pruner.RunOnceAsync(default);
            (await db.QueueDispatchOutbox.CountAsync(e => e.EventType == BackendControlCommandConsumerService.HistoryObservationEventType))
                .Should().Be(0);
            (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == second.Attempt.Id)).BackendJobId.Should().Be(secondUid);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
            page = [early];
            if (idleOnly)
            {
                (await db.JobStateHistories.OrderByDescending(h => h.TransitionedAtUtc).FirstAsync(h => h.RetiredPrinterId == id))
                    .RetiredBackendJobId.Should().BeNull();
            }
            else if (scenario == "early-sync" || mixedIdle)
            {
                await SyncEarlyAsync();
                (await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter().CountAsync()).Should().Be(0);
                (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Queued);
                early.StartTime = secondStart + 6;
            }
            else if (scenario == "different-key")
            {
                early.JobId = "separate-print";
            }
            else if (scenario == "different-source")
            {
                (await db.Printers.SingleAsync()).BackendPort++;
                await db.SaveChangesAsync();
            }

            await SyncEarlyAsync();
            PrintJob separate = await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter().SingleAsync();
            separate.Id.Should().NotBe(fixture.JobId);
            separate.ExternalJobId.Should().Be(early.JobId);
            PrintJob queued = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
            queued.Status.Should().Be(PrintJobStatus.Queued);
            queued.CompletedCopies.Should().Be(1);
            return;
        }

        if (scenario == "incident")
        {
            await SyncDispatchedCopyAsync(db, fixture, "second-copy", second.Attempt.Id);
            await CheckIncidentAsync(AttentionActionKind.Cancel, scenario, fixture);
            return;
        }

        // A delayed full page can arrive before copy two's first active sync. Neither
        // a new occurrence nor duplicate repair may claim its unlinked native row.
        var unrelated = replacement ?? new HistoryJob
        {
            JobId = octo ? early.JobId : "other-print",
            Filename = remaining.Name!,
            Status = "failed",
            StartTime = secondStart - 60,
            EndTime = secondStart - 30,
        };
        var history = new Mock<IPrintersService>(MockBehavior.Strict);
        history.Setup(p => p.GetHistoryListAsync(id, It.IsAny<int?>(), 0, null, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [unrelated] });
        await using (AppDbContext sync = CreateContext())
        {
            await CreateManagementService(sync, history.Object).SeedHistoryFromPrintersAsync();
        }

        history.VerifyAll();
        PrintJob owner = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
        owner.Status.Should().Be(PrintJobStatus.Printing);
        owner.ExternalJobId.Should().BeNull();
        owner.CompletedCopies.Should().Be(1);
        PrintJob other = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == unrelated.JobId);
        other.Id.Should().NotBe(fixture.JobId);
        other.Status.Should().Be(PrintJobStatus.Failed);
        var completion = CreateCompletionService(db);
        (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded, first))).Should().BeFalse();
        var stats = new StatisticsService(db);
        async Task<bool> WitnessVisibleAsync() => await db.QueueDispatchOutbox.AsNoTracking().AnyAsync(e =>
            e.AttemptId == second.Attempt.Id && e.EventType == BackendControlCommandConsumerService.HistoryObservationEventType);

        if (scenario == "ambiguous-completion")
        {
            // Simulate adjacent copies sharing a printer second. Ignore the
            // retired key before deciding whether there is a unique witness.
            (await db.JobStateHistories.Where(h => h.RetiredBackendJobId == "first-copy")
                .ExecuteUpdateAsync(s => s.SetProperty(h => h.RetiredStartMin, secondStart)
                    .SetProperty(h => h.RetiredStartMax, secondStart))).Should().Be(1);
            page =
            [
                new HistoryJob { JobId = "first-copy", Filename = early.Filename, StartTime = secondStart, Status = "completed" },
                early,
                new HistoryJob { JobId = "competing", Filename = early.Filename, StartTime = secondStart + 1, Status = "completed" },
            ];
            await SyncEarlyAsync();
            (await db.QueueDispatchOutbox.CountAsync(e => e.AttemptId == second.Attempt.Id &&
                e.EventType == BackendControlCommandConsumerService.HistoryObservationEventType)).Should().Be(2);
            (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded))).Should().BeTrue();
            (await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.Id == second.Attempt.Id))
                .RetiredBackendJobId.Should().BeNull();
            await SyncEarlyAsync();
            (await db.PrintJobs.AsNoTracking().Where(j => j.WasSeededFromHistory && j.Status == PrintJobStatus.Completed)
                .Select(j => j.ExternalJobId).ToListAsync()).Should().BeEquivalentTo(early.JobId, "competing");
            return;
        }

        bool adHocReuse = scenario is "octo-uid-adhoc" or "octo-uid-adhoc-active" or "octo-uid-adhoc-released";
        if (adHocReuse || scenario is "uid-preclaim" or "uid-outside" or "uid-repoint" or "octo-uid-ambiguous" or "octo-uid-confirmed")
        {
            (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded))).Should().BeTrue();
            Guid? nextAttempt = null;
            if (adHocReuse)
            {
                db.ChangeTracker.Clear();
                var completed = (await db.JobStateHistories.SingleAsync(h => h.Id == second.Attempt.Id)).TransitionedAtUtc;
                var clock = new ManualTimeProvider();
                clock.Advance(new DateTimeOffset(DateTime.SpecifyKind(completed, DateTimeKind.Utc)).AddSeconds(1) - clock.GetUtcNow());
                var adHoc = CreateClaim(db, reader, timeProvider: clock);
                var next = await adHoc.AcquireAdHocClaimAsync(new AdHocDispatchClaimRequest(id, "op", "PrinterFile", uploaded));
                next.Success.Should().BeTrue(next.ErrorDetail);
                next.Attempt!.PrintJobId.Should().BeNull();
                nextAttempt = next.Attempt.Id;
                (await adHoc.RecordBackendAcceptedAsync(next.Attempt.Id, secondUid)).Should().BeTrue();
                early.StartTime = clock.GetUtcNow().ToUnixTimeSeconds() + 1;
                if (scenario == "octo-uid-adhoc-active")
                {
                    early.Status = "in_progress";
                    early.EndTime = null;
                    await SyncEarlyAsync();
                    var active = await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter().SingleAsync();
                    active.ExternalJobId.Should().Be($"{secondUid}@{(long)early.StartTime}");
                    early.Status = "completed";
                }

                early.EndTime = early.StartTime + 10;
                if (scenario == "octo-uid-adhoc-released")
                {
                    clock.Advance(TimeSpan.FromMinutes(11));
                    var backend = new Mock<IPrintersService>(MockBehavior.Strict);
                    backend.Setup(p => p.GetStatusDtoAsync(id, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(new PrinterStatusDto(id, true, "idle"));
                    backend.Setup(p => p.ProbeHistoryJobAsync(id, early.JobId, It.IsAny<CancellationToken>()))
                        .ReturnsAsync(HistoryJobProbeResult.Found(early));
                    await RunReconciliationAsync(backend.Object, clock);
                    backend.VerifyAll();
                    (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
                    nextAttempt = null;
                }
            }
            else if (scenario == "uid-repoint")
            {
                (await db.Printers.SingleAsync()).BackendPort++;
                await db.SaveChangesAsync();
            }
            else if (scenario == "octo-uid-ambiguous")
            {
                page =
                [
                    early,
                    new HistoryJob { JobId = early.JobId, Filename = early.Filename, StartTime = secondStart + 1, Status = "completed" },
                ];
            }
            else if (!octo)
            {
                early.StartTime = scenario == "uid-preclaim" ? secondStart - 5 : secondStart + 92;
                early.EndTime = early.StartTime + 10;
            }

            await SyncEarlyAsync();
            await SyncEarlyAsync();
            var marker = await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.Id == second.Attempt.Id);
            marker.RetiredBackendJobId.Should().Be(secondUid);
            long? expected = scenario == "octo-uid-confirmed" ? secondStart + 2 : null;
            marker.RetiredStartMin.Should().Be(expected);
            marker.RetiredStartMax.Should().Be(expected);
            (await stats.GetSummaryAsync(null)).CompletedJobs.Should().Be(scenario switch
            {
                "octo-uid-ambiguous" => 3,
                "octo-uid-confirmed" => 1,
                _ => 2,
            });
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == other.Id)).Status.Should().Be(PrintJobStatus.Failed);
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).CompletedCopies.Should().Be(2);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(nextAttempt);
            if (adHocReuse)
            {
                var independent = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.WasSeededFromHistory && j.Status == PrintJobStatus.Completed);
                independent.ActualStartTime.Should().Be(DateTimeOffset.FromUnixTimeSeconds((long)early.StartTime).UtcDateTime);
                independent.ExternalJobId.Should().Be($"{secondUid}@{(long)early.StartTime}");
            }

            (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
            return;
        }

        bool claimSecond = scenario is "claim-second" or "claim-second-before-observation";
        if (claimSecond || scenario is "first-harvest" or "first-harvest-unrelated" or "before-observation" or "stale-printing" or "stale-paused")
        {
            if (scenario == "first-harvest-unrelated")
            {
                early.JobId = "later-run";
                early.StartTime += 90;
                early.EndTime += 90;
            }

            async Task CompleteBeforeObservationAsync()
            {
                (await WitnessVisibleAsync()).Should().BeFalse();
                (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded))).Should().BeTrue();
                (await stats.GetSummaryAsync(null)).CompletedJobs.Should().Be(1);
                var pin = await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.Id == second.Attempt.Id);
                pin.RetiredBackendJobId.Should().Be(secondUid);
                pin.RetiredStartMin.Should().BeNull();
                pin.RetiredStartMax.Should().BeNull();
            }

            if (claimSecond)
            {
                early.StartTime = secondStart;
            }

            if (scenario is "before-observation" or "claim-second-before-observation")
            {
                var race = new AbortRaceInterceptor { BeforeOrphanCommit = CompleteBeforeObservationAsync };
                await SyncEarlyAsync(new OrphanRaceInterceptor(race));
                race.BeforeOrphanCommit.Should().BeNull();
                if (claimSecond)
                {
                    var bound = await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.Id == second.Attempt.Id);
                    bound.RetiredStartMin.Should().Be(secondStart);
                    bound.RetiredStartMax.Should().Be(secondStart);
                }
            }
            else
            {
                await CompleteBeforeObservationAsync();
                if (scenario is "stale-printing" or "stale-paused")
                {
                    early.Status = scenario == "stale-paused" ? "paused" : "in_progress";
                    early.EndTime = null;
                    await SyncEarlyAsync();
                    (await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter().AnyAsync()).Should().BeFalse();
                    var pending = await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.Id == second.Attempt.Id);
                    pending.RetiredStartMin.Should().BeNull();
                    pending.RetiredStartMax.Should().BeNull();
                    early.Status = "completed";
                    early.EndTime = secondStart + 22;
                }

                await SyncEarlyAsync();
            }

            await SyncEarlyAsync();
            (await stats.GetSummaryAsync(null)).CompletedJobs.Should().Be(secondUid is null ? 2 : 1);
            (await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter().AnyAsync()).Should().BeFalse();
            (await WitnessVisibleAsync()).Should().BeFalse();
            var credited = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
            credited.CompletedCopies.Should().Be(2);
            credited.ExternalJobId.Should().BeNull();
            credited.SourcePrinterId.Should().BeNull();
            var transition = await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.Id == second.Attempt.Id);
            transition.RetiredBackendJobId.Should().Be(secondUid);
            if (secondUid is not null)
            {
                transition.RetiredStartMin.Should().Be((long)early.StartTime);
                transition.RetiredStartMax.Should().Be((long)early.StartTime);
                (await db.PrintJobs.AnyAsync(j => j.ExternalJobId == secondUid)).Should().BeFalse();
                early.StartTime += claimSecond ? 1 : 90;
                early.EndTime = early.StartTime + 20;
                await SyncEarlyAsync();
                await SyncEarlyAsync();
                (await stats.GetSummaryAsync(null)).CompletedJobs.Should().Be(2);
            }

            // The separate provider run must itself be idempotent.
            var imported = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == early.JobId);
            imported.WasSeededFromHistory.Should().BeTrue();
            imported.Status.Should().Be(PrintJobStatus.Completed);
            imported.ActualStartTime.Should().Be(DateTimeOffset.FromUnixTimeSeconds((long)early.StartTime).UtcDateTime);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
            (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
            return;
        }

        if (competing)
        {
            // Another host can run a full import while this host holds a deferred
            // page. The in-process history semaphore is not shared between hosts.
            await using var deferred = CreateContext();
            var printer = await deferred.Printers.AsNoTracking().SingleAsync();
            var protection = replay
                ? await BackendControlCommandConsumerService.ObserveHistoryPageAsync(
                    deferred, printer, [(early.JobId, (long)early.StartTime, early.Filename)],
                    new DbOutboxSequenceAllocator(), DateTime.UtcNow, default)
                : await BackendControlCommandConsumerService.GetAbortHistoryProtectionAsync(
                    deferred, printer, [(early.JobId, (long)early.StartTime)], default);
            protection.DeferHistory(early.JobId, early.JobId, early.Filename, (long)early.StartTime, PrintJobStatus.Completed)
                .Should().BeTrue();
            if (replay)
            {
                (await db.QueueDispatchOutbox.AsNoTracking().SingleAsync(e => e.AttemptId == second.Attempt.Id &&
                    e.EventType == BackendControlCommandConsumerService.HistoryObservationEventType))
                    .Status.Should().Be(QueueOutboxEventStatus.Published);
                (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Printing);
            }

            (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded))).Should().BeTrue();
            var later = new HistoryJob
            {
                JobId = octo ? early.JobId : "later-print",
                Filename = early.Filename,
                Status = "failed",
                StartTime = secondStart + 30,
                EndTime = secondStart + 45,
            };
            page = !replay ? [later] : scenario!.EndsWith("-first", StringComparison.Ordinal) ? [early, later] : [later, early];
            await SyncEarlyAsync();
            var confirmed = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
            confirmed.Status.Should().Be(PrintJobStatus.Completed);
            confirmed.ExternalJobId.Should().BeNull();
            (await stats.GetSummaryAsync(null)).CompletedJobs.Should().Be(1);
            await using var transaction = await QueueOutboxTransactionScope.BeginAsync(deferred);
            var result = await BackendControlCommandConsumerService.ExcludeConcurrentAbortsAsync(
                deferred, printer, new HashSet<string>(), protection, new DbOutboxSequenceAllocator(), DateTime.UtcNow, default);
            result.Observed.Should().Be(!replay, "a report already consumed by the callback must not be attached twice");
            await deferred.SaveChangesAsync();
            await transaction.CommitAsync();
            page = [early];
        }
        else if (callbackWins)
        {
            // The observation now commits separately. Race the actual page write
            // only after a different context can see the qualified report.
            bool completedBeforePageWrite = false;
            var race = new AbortRaceInterceptor
            {
                BeforeOrphanCommit = async () =>
                {
                    completedBeforePageWrite = await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded));
                },
            };
            await SyncEarlyAsync(new OrphanRaceInterceptor(race, WitnessVisibleAsync));
            race.BeforeOrphanCommit.Should().BeNull();
            completedBeforePageWrite.Should().BeTrue();
        }
        else if (terminalFirst)
        {
            if (scenario is "newest-first" or "oldest-first")
            {
                page = scenario == "newest-first" ? [early, unrelated] : [unrelated, early];
            }

            await SyncEarlyAsync();
            (await db.PrintJobs.AsNoTracking().CountAsync(j => j.Status == PrintJobStatus.Completed)).Should().Be(0);
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId)).Status.Should().Be(PrintJobStatus.Printing);
        }
        else if (scenario == "octo-linked")
        {
            await SyncDispatchedCopyAsync(db, fixture, early.JobId, second.Attempt.Id, terminalBeforeCallback: true,
                importKey: $"{early.JobId}@{secondStart + 2}");
        }
        else
        {
            await SyncDispatchedCopyAsync(db, fixture, "second-copy", second.Attempt.Id, terminalBeforeCallback: true);
        }

        // The subscription and polling callbacks carry the previous filename alone.
        if (!callbackWins)
        {
            (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded))).Should().BeTrue();
        }

        (await completion.MarkCurrentJobAsCompletedAsync(id, "complete", new(uploaded))).Should().BeFalse();
        if (terminalFirst || scenario is "linked-intermediate" or "linked-final" or "octo-linked")
        {
            await SyncEarlyAsync();
            await SyncEarlyAsync();
            PrintJob independent = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == unrelated.JobId);
            independent.Id.Should().Be(other.Id);
            independent.Status.Should().Be(PrintJobStatus.Failed);
            if (scenario is "intermediate" or "linked-intermediate" or "callback-wins")
            {
                (await db.PrintJobs.CountAsync()).Should().Be(2);
                var next = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
                next.Status.Should().Be(PrintJobStatus.Queued);
                next.CompletedCopies.Should().Be(2);
                next.ActualStartTime.Should().BeNull();
                next.SourcePrinterId.Should().BeNull();
                next.ExternalJobId.Should().BeNull();
                var retired = await db.JobStateHistories.AsNoTracking().SingleAsync(h => h.RetiredBackendJobId == early.JobId);
                retired.JobId.Should().Be(fixture.JobId);
                retired.RetiredStartMin.Should().Be(secondStart + 2);
                retired.RetiredStartMax.Should().Be(secondStart + 2);
                (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
                (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCopyCompleted)).Should().Be(2);
                (await db.QueueDispatchOutbox.AnyAsync(c => c.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().BeFalse();
                return;
            }

            var credited = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Status == PrintJobStatus.Completed);
            credited.Id.Should().Be(fixture.JobId);
            credited.SourcePrinterId.Should().BeNull();
            credited.ExternalJobId.Should().BeNull();
            var marker = await db.JobStateHistories.AsNoTracking().SingleAsync(h =>
                h.RetiredBackendJobId != null && h.JobId == fixture.JobId && h.ToState == nameof(PrintJobStatus.Completed));
            marker.RetiredBackendJobId.Should().BeOneOf(early.JobId, $"{early.JobId}@{secondStart + 2}");
            marker.JobId.Should().Be(fixture.JobId);
            marker.RetiredPrinterId.Should().Be(id);
            marker.RetiredStartMin.Should().Be(secondStart + 2);
            marker.RetiredStartMax.Should().Be(secondStart + 2);
            if (competing)
            {
                string failedId = octo ? $"{early.JobId}@{secondStart + 30}" : "later-print";
                (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == failedId))
                    .Status.Should().Be(PrintJobStatus.Failed);
                (await stats.GetSummaryAsync(null)).CompletedJobs.Should().Be(1);
            }

            (await db.PrintJobs.CountAsync()).Should().Be(competing ? 3 : 2);
            early.StartTime = secondStart + 60;
            early.EndTime = secondStart + 90;
            early.Status = "failed";
            await SyncEarlyAsync();
            string laterId = octo ? $"{early.JobId}@{secondStart + 60}" : early.JobId;
            var later = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == laterId);
            later.Id.Should().NotBe(fixture.JobId);
            later.Status.Should().Be(PrintJobStatus.Failed);
        }

        PrintJob finished = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
        finished.Status.Should().Be(PrintJobStatus.Completed);
        finished.CompletedCopies.Should().Be(2);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCopyCompleted)).Should().Be(1);
        (await db.QueueDispatchOutbox.CountAsync(c => c.EventType == DispatchClaimService.EventTypeJobCompleted)).Should().Be(1);
    }

    private async Task<long> SyncDispatchedCopyAsync(
        AppDbContext db, Fixture fixture, string uid, Guid attemptId, bool terminalBeforeCallback = false, string? importKey = null)
    {
        Guid id = fixture.PrinterId;
        PrintJob active = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
        var history = new HistoryJob
        {
            JobId = uid,
            Filename = active.Name,
            Status = "in_progress",
            StartTime = new DateTimeOffset(DateTime.SpecifyKind(active.ActualStartTime!.Value, DateTimeKind.Utc)).ToUnixTimeSeconds() + 2,
        };
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.GetHistoryListAsync(id, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
            It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [history] });
        await using AppDbContext sync = CreateContext();
        var service = CreateManagementService(sync, printers.Object);
        await service.SyncActiveExternalJobsFromPrintersAsync();
        await service.SeedHistoryFromPrintersAsync();
        if (terminalBeforeCallback)
        {
            history.Status = "completed";
            history.EndTime = history.StartTime + 1;
            await using AppDbContext early = CreateContext();
            var worker = CreateManagementService(early, printers.Object);
            await worker.SyncActiveExternalJobsFromPrintersAsync();
            await worker.SeedHistoryFromPrintersAsync();
            var pending = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == fixture.JobId);
            pending.Status.Should().Be(PrintJobStatus.Printing);
            pending.CompletedCopies.Should().Be(1);
        }

        PrintJob owner = await db.PrintJobs.AsNoTracking().WhereOccupiesPrinter().SingleAsync();
        owner.Id.Should().Be(fixture.JobId);
        owner.ExternalJobId.Should().Be(importKey ?? uid);
        (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
        return (long)history.StartTime;
    }

    [Theory]
    [InlineData("linked")]
    [InlineData("linked-pruned")]
    [InlineData("pending")]
    [InlineData("staged")]
    [InlineData("recovery")]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_OctoPrintReusedName_ProtectsProviderAndQualifiedOccurrence(string order) =>
        CheckOctoPrintOccurrenceAsync(order);

    [Theory]
    [InlineData("pending", 0)]
    [InlineData("pending", -1)]
    [InlineData("staged", 0)]
    [InlineData("applied", -1)]
    [InlineData("applied", 0)]
    [InlineData("staged-applied", -1)]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_PrunedOctoPrintName_UnknownStartCannotBypassQualifiedLink(string order, int start) =>
        CheckOctoPrintOccurrenceAsync(order, start);

    private async Task CheckOctoPrintOccurrenceAsync(string order, int? missingStart = null)
    {
        await using AppDbContext db = CreateContext();
        string file = missingStart.HasValue ? "race@2.gcode" : "race.gcode";
        bool pruned = order == "linked-pruned" || missingStart.HasValue;
        bool linked = order == "linked" || pruned;
        var (fixture, attemptId) = await SeedTerminalRaceAsync(db, linked ? null : file, backend: PrinterBackend.OctoPrint);
        Guid id = fixture.PrinterId;
        db.ChangeTracker.Clear();
        PrintJob owner = await db.PrintJobs.SingleAsync();
        if (linked)
        {
            owner.Name = file;
        }

        DateTime start = owner.ActualStartTime!.Value.AddMinutes(-1);
        owner.ActualStartTime = start;
        (await db.QueueDispatchAttempts.SingleAsync(a => a.Id == attemptId)).ClaimedAtUtc = start;
        long second = new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)).ToUnixTimeSeconds();
        var older = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = file,
            ExternalJobId = file,
            SourcePrinterId = id,
            AssignedPrinterId = id,
            WasSeededFromHistory = true,
            ActualStartTime = start.AddHours(-1),
            Status = PrintJobStatus.Failed,
        };
        db.PrintJobs.Add(older);
        var state = await db.PrinterServiceStates.SingleOrDefaultAsync();
        if (state is null)
        {
            state = new PrinterServiceState { PrinterId = id };
            db.PrinterServiceStates.Add(state);
        }

        bool recovery = order == "recovery";
        if (recovery)
        {
            state.LastHistorySeedUtc = start.AddDays(1);
        }

        await db.SaveChangesAsync();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var history = new HistoryJob { JobId = file, Filename = file, Status = "in_progress", StartTime = linked ? second : second + 1 };
        var malformed = new HistoryJob
        {
            JobId = "bad.gcode",
            Filename = "bad.gcode",
            Status = "completed",
            StartTime = second + 5,
            EndTime = double.PositiveInfinity,
        };
        HistoryJob[] page = recovery ? [history, malformed] : [history];
        printers.Setup(p => p.GetHistoryListAsync(id, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
            It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => new HistoryListResponse { Count = page.Length, Jobs = page });
        string key = $"{file}@{second}";
        if (linked)
        {
            await using var link = CreateContext();
            await CreateManagementService(link, printers.Object).SyncActiveExternalJobsFromPrintersAsync();
            db.ChangeTracker.Clear();
            owner = await db.PrintJobs.SingleAsync(j => j.Id == fixture.JobId);
            owner.ExternalJobId.Should().Be(key);
            if (pruned)
            {
                await db.PrintJobs.Where(j => j.Id == older.Id).ExecuteDeleteAsync();
            }
        }

        async Task QueueAbortAsync() =>
            await SeedLegacyControlAsync(CreateManagementService(db, printers.Object), owner, abort: true);
        printers.Setup(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        var race = new AbortRaceInterceptor();
        if (order == "staged-applied")
        {
            race.BeforeOrphanCommit = async () =>
            {
                await QueueAbortAsync();
                await ProcessControlCommandsAsync(printers.Object);
            };
        }
        else if (order == "staged")
        {
            race.BeforeOrphanCommit = QueueAbortAsync;
        }
        else
        {
            await QueueAbortAsync();
        }

        history.Status = "cancelled";
        int expectedCount = pruned ? 1 : 2;
        var neighbor = new HistoryJob { JobId = "race", Filename = "race", Status = "completed", StartTime = 0 };
        if (missingStart.HasValue && order != "applied")
        {
            history.StartTime = missingStart.Value;
            page = [history, neighbor];
            expectedCount++;
        }

        await using (var import = CreateContext(new OrphanRaceInterceptor(race)))
        {
            await CreateManagementService(import, printers.Object).SeedHistoryFromPrintersAsync();
        }

        race.BeforeOrphanCommit.Should().BeNull();
        (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().Be(recovery ? DateTime.UnixEpoch : null);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == owner.Id)).Status.Should()
            .Be(order == "staged-applied" ? PrintJobStatus.Queued : PrintJobStatus.Printing);
        (await db.PrintJobs.CountAsync()).Should().Be(expectedCount);
        if (missingStart.HasValue && order != "applied")
        {
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == neighbor.JobId))
                .Status.Should().Be(PrintJobStatus.Completed);
        }

        if (order != "staged-applied")
        {
            await ProcessControlCommandsAsync(printers.Object);
        }

        (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == attemptId)).BackendJobId.Should().Be(linked ? null : file);
        async Task ReplayAsync()
        {
            await using var sync = CreateContext();
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
        }

        if (missingStart.HasValue)
        {
            history.StartTime = missingStart.Value;
            neighbor.JobId = "race@2.gcode@other";
            neighbor.Filename = neighbor.JobId;
            page = [history, neighbor];
            expectedCount++;
            await ReplayAsync();
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == neighbor.JobId))
                .Status.Should().Be(PrintJobStatus.Completed);
            (await db.PrintJobs.AnyAsync(j => j.ExternalJobId == file)).Should().BeFalse();
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().BeNull();
            history.StartTime = second;
            page = [history];
        }

        await ReplayAsync();
        (await db.PrintJobs.CountAsync()).Should().Be(expectedCount);
        if (recovery)
        {
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().Be(DateTime.UnixEpoch);
            malformed.EndTime = second + 10;
            await ReplayAsync();
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == malformed.JobId)).Status.Should().Be(PrintJobStatus.Completed);
        }

        (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should()
            .Be(DateTimeOffset.FromUnixTimeSeconds((long)(recovery ? malformed.StartTime : history.StartTime)).UtcDateTime);
        history.StartTime += 3600;
        history.Status = "completed";
        await ReplayAsync();
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == owner.Id)).Status.Should().Be(PrintJobStatus.Queued);
        if (!pruned)
        {
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == older.Id)).Status.Should().Be(PrintJobStatus.Failed);
        }

        string nextKey = pruned ? file : $"{file}@{(long)history.StartTime}";
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == nextKey))
            .Status.Should().Be(PrintJobStatus.Completed);
        printers.Verify(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_NoUidUpgrade_RetiresOnlyTheLinkedHistoryOccurrence() =>
        CheckLinkedOccurrenceAsync(null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "DbHeavy")]
    public Task OperatorAbort_NoUidUpgrade_PendingLinkCannotMigrateToAnotherJob(bool staged) =>
        CheckLinkedOccurrenceAsync(staged);

    private async Task CheckLinkedOccurrenceAsync(bool? staged)
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, Guid attemptId) = await SeedTerminalRaceAsync(db, null);
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        Guid id = fixture.PrinterId;
        var history = new HistoryJob
        {
            JobId = "linked-only",
            Filename = (await db.PrintJobs.SingleAsync()).Name!,
            Status = "in_progress",
            StartTime = new DateTimeOffset((await db.QueueDispatchAttempts.SingleAsync()).ClaimedAtUtc).ToUnixTimeSeconds(),
        };
        printers.Setup(p => p.GetHistoryListAsync(id, It.IsAny<int?>(), 0, It.IsAny<DateTime?>(), null,
            It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HistoryListResponse { Count = 1, Jobs = [history] });
        async Task SyncHistoryAsync(bool full)
        {
            await using AppDbContext sync = CreateContext();
            var management = CreateManagementService(sync, printers.Object);
            await management.SyncActiveExternalJobsFromPrintersAsync();
            if (full)
            {
                await management.SeedHistoryFromPrintersAsync();
            }
        }

        await SyncHistoryAsync(false);
        db.ChangeTracker.Clear();
        PrintJob job = await db.PrintJobs.SingleAsync();
        job.Id.Should().Be(fixture.JobId);
        job.ExternalJobId.Should().Be(history.JobId);
        job.SourcePrinterId.Should().Be(id);
        async Task QueueAbortAsync() =>
            await SeedLegacyControlAsync(CreateManagementService(db, printers.Object), job, abort: true);
        if (staged != true)
        {
            await QueueAbortAsync();
            db.ChangeTracker.Clear();
            IMigrator migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261217224328_AddToolheadCurrentSpoolSource");
            await migrator.MigrateAsync();
        }

        if (staged.HasValue)
        {
            var second = new PrintJob
            {
                Id = Guid.NewGuid(),
                Name = job.Name,
                AssignedPrinterId = id,
                Status = PrintJobStatus.Queued,
                QueuedAt = job.ActualStartTime!.Value,
                QueuePosition = 2,
            };
            db.PrintJobs.Add(second);
            if (!await db.PrinterServiceStates.AnyAsync())
            {
                db.PrinterServiceStates.Add(new PrinterServiceState { PrinterId = id });
            }

            await db.SaveChangesAsync();
            var race = new AbortRaceInterceptor();
            if (staged.Value)
            {
                race.BeforeHistoryLoad = QueueAbortAsync;
            }

            await using AppDbContext sync = CreateContext(race);
            await CreateManagementService(sync, printers.Object).SeedHistoryFromPrintersAsync();
            race.BeforeHistoryLoad.Should().BeNull();
            (await db.PrintJobs.CountAsync()).Should().Be(2);
            (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).ExternalJobId.Should().Be(history.JobId);
            PrintJob untouched = await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == second.Id);
            untouched.ExternalJobId.Should().BeNull();
            untouched.SourcePrinterId.Should().BeNull();
            untouched.Status.Should().Be(PrintJobStatus.Queued);
            (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().BeNull();
        }

        printers.Setup(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        await ProcessControlCommandsAsync(printers.Object);
        (await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == attemptId)).BackendJobId.Should().BeNull();
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Queued);
        history.Status = "cancelled";
        history.EndTime = history.StartTime + 1;
        await SyncHistoryAsync(true);
        (await db.PrintJobs.CountAsync()).Should().Be(staged.HasValue ? 2 : 1);
        (await db.PrintJobs.AnyAsync(j => j.ExternalJobId != null || j.Status != PrintJobStatus.Queued)).Should().BeFalse();
        if (staged.HasValue)
        {
            (await db.PrinterServiceStates.AsNoTracking().SingleAsync()).LastHistorySeedUtc.Should().Be(job.ActualStartTime);
        }

        history.StartTime += 60;
        history.EndTime = history.StartTime + 1;
        history.Status = "completed";
        await SyncHistoryAsync(true);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.ExternalJobId == history.JobId)).Id.Should().NotBe(job.Id);
        (await db.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == job.Id)).Status.Should().Be(PrintJobStatus.Queued);
        printers.Verify(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()), Times.Once);
        printers.Verify(p => p.GetHistoryJobAsync(id, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(false, false, "race-uid")]
    [InlineData(true, false, "race-uid")]
    [InlineData(false, true, null)]
    [InlineData(true, true, "race-uid")]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_AcceptedDispatchUpgrade_PreservesOnlyActiveOwner(bool sent, bool repoint, string? uid)
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, Guid attemptId) = await SeedTerminalRaceAsync(db, uid);
        Guid id = fixture.PrinterId;
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        await SeedLegacyControlAsync(CreateManagementService(db, printers.Object), await db.PrintJobs.SingleAsync(), abort: true);
        printers.Setup(p => p.ExecuteQueuedAbortAsync(id, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(sent ? BackendControlOutcome.Unknown("Lost response") : BackendControlOutcome.Accepted());
        if (sent)
        {
            await ProcessControlCommandsAsync(printers.Object);
            await db.QueueDispatchOutbox.Where(c => c.EventType == BackendControlCommandConsumerService.EventType)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastAttemptedAtUtc, DateTime.UtcNow.AddHours(-1)));
        }

        db.ChangeTracker.Clear();
        IMigrator migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261217224328_AddToolheadCurrentSpoolSource");
        await migrator.MigrateAsync();
        QueueDispatchAttempt active = await db.QueueDispatchAttempts.AsNoTracking().SingleAsync(a => a.Id == attemptId);
        active.TerminalAtUtc.Should().NotBeNull();
        active.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Accepted);
        active.PrinterEndpointHashAtClaim.Should().BeNull();
        Printer printer = await db.Printers.SingleAsync();
        long revision = printer.Revision;
        if (repoint)
        {
            printer.BackendPort++;
            await db.SaveChangesAsync();
        }

        printers.Setup(p => p.GetStatusDtoAsync(id, It.IsAny<CancellationToken>())).ReturnsAsync(new PrinterStatusDto(id, true, "idle"));
        printers.Setup(p => p.GetHistoryJobAsync(id, "race-uid", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryJob { JobId = "race-uid", Filename = "race.gcode", Status = "cancelled" });
        await ReconcileControlCommandsAsync(printers.Object);
        await ProcessControlCommandsAsync(printers.Object);
        printers.Verify(p => p.ExecuteQueuedAbortAsync(id, revision, It.IsAny<CancellationToken>()), sent || !repoint ? Times.Once : Times.Never);
        printers.Verify(p => p.GetStatusDtoAsync(id, It.IsAny<CancellationToken>()), sent && !repoint ? Times.Once : Times.Never);
        printers.Verify(p => p.GetHistoryJobAsync(id, "race-uid", It.IsAny<CancellationToken>()), sent && !repoint ? Times.Once : Times.Never);
        printers.VerifyNoOtherCalls();
        (await db.PrintJobs.SingleAsync()).Status.Should().Be(repoint ? PrintJobStatus.Printing : PrintJobStatus.Queued);
        (await db.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().Be(repoint ? attemptId : null);
        if (!repoint && uid is not null)
        {
            (await db.JobStateHistories.SingleAsync(h => h.RetiredBackendJobId == uid)).RetiredLegacyPrinterRevision.Should().Be(revision);
        }
    }

    [Theory]
    [InlineData("expired", "unknown", PrintJobStatus.Queued)]
    [InlineData("rejected", "unknown", PrintJobStatus.Queued)]
    [InlineData("abandoned", "unknown", PrintJobStatus.Queued)]
    [InlineData("late-rejection", "unknown", PrintJobStatus.Failed)]
    [InlineData("expired", "completed", PrintJobStatus.Completed)]
    [InlineData("expired", "failed", PrintJobStatus.Failed)]
    [Trait("Category", "DbHeavy")]
    public async Task OperatorAbort_RetainedCancellationWithLivePeer_OnlyExactHistoryOverridesAcceptance(
        string retirement, string history, PrintJobStatus expected)
    {
        await using AppDbContext db = CreateContext();
        (Fixture fixture, Guid attemptId) = await SeedTerminalRaceAsync(db);
        var clock = new ManualTimeProvider();
        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        var firstReply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var peerReply = new TaskCompletionSource<BackendControlOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        printers.Setup(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()))
            .Returns(async () => await (++calls == 1 ? firstReply.Task : peerReply.Task));
        printers.Setup(p => p.GetStatusDtoAsync(fixture.PrinterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(fixture.PrinterId, true, "idle"));
        printers.Setup(p => p.GetHistoryJobAsync(fixture.PrinterId, "race-uid", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HistoryJob { JobId = "race-uid", Filename = "race.gcode", Status = history });
        JobQueueController controller = CreateJobQueueController(
            CreateManagementService(db), Mock.Of<IBedClearAcknowledgementService>(), db,
            controls: CreateOperatorControls(fixture.PrinterId, printers.Object, clock));
        Task<IActionResult> first = controller.AbortPrintAsync(fixture.JobId);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()), Times.Once);
        await using (AppDbContext callback = CreateContext())
        {
            (await CreateCompletionService(callback).MarkCurrentJobAsFailedAsync(
                fixture.PrinterId, "cancelled", new("race.gcode") { IsCancellation = true })).Should().BeFalse();
        }

        if (retirement == "abandoned")
        {
            firstReply.SetException(new InvalidOperationException("Sender exited before recording delivery."));
        }
        else
        {
            firstReply.SetResult(retirement is "rejected" or "late-rejection"
                ? BackendControlOutcome.Rejected("rejected", "Rejected")
                : BackendControlOutcome.Unknown("Lost reply"));
        }

        (await first).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(
            retirement == "abandoned" ? 500 : retirement is "rejected" or "late-rejection" ? 502 : 503);
        IQueryable<QueueDispatchOutbox> receipts = db.QueueDispatchOutbox.AsNoTracking()
            .Where(c => c.EventType == BackendControlCommandConsumerService.ObservationEventType && c.AttemptId == attemptId);
        QueueDispatchOutbox retiring = await receipts.SingleAsync();
        retiring.PayloadJson.Should().Contain("\"cancellationObserved\":true");
        clock.Advance(retirement == "expired" ? TimeSpan.FromHours(25) : TimeSpan.FromMinutes(6));

        Task<IActionResult>? peer = null;
        async Task RegisterPeerAsync()
        {
            peer = controller.AbortPrintAsync(fixture.JobId);
            (await receipts.AnyAsync(c => c.Id != retiring.Id && c.Status == QueueOutboxEventStatus.Processing &&
                c.FailureCode == "abort_in_flight")).Should().BeTrue("the second registration must commit before fallback");
        }

        var race = new AbortRaceInterceptor();
        var spoolman = new Mock<ISpoolmanService>();
        var backend = new Mock<Farm.Infrastructure.Contracts.Printers.IBackendClient>();
        backend.As<ISupportsFilamentUsageQuery>()
            .Setup(q => q.GetLastJobFilamentUsageGramsAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(12.5);
        var factory = new Mock<IBackendClientFactory>();
        factory.Setup(f => f.GetClient(It.IsAny<int>())).Returns(backend.Object);
        if (retirement == "expired")
        {
            await RegisterPeerAsync();
        }
        else if (retirement == "late-rejection")
        {
            spoolman.Setup(s => s.GetSpoolByIdAsync(SpoolId, It.IsAny<CancellationToken>())).Returns(async () =>
            {
                if (peer is null)
                {
                    await RegisterPeerAsync();
                }

                return new SpoolmanSpoolDto(SpoolId, "PLA spool", Material, 500, null, false);
            });
            spoolman.Setup(s => s.ConsumeFilamentAsync(SpoolId, 12.5, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        }
        else
        {
            // The original rejection/abandonment scan has already missed this registration.
            race.BeforeOrphanCommit = RegisterPeerAsync;
        }

        await using ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(_connectionString).AddInterceptors(new OrphanRaceInterceptor(race)))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddScoped<IPrintJobCompletionService>(s => new PrintJobCompletionService(
                s.GetRequiredService<AppDbContext>(), CreateHubContext(), NullLogger<PrintJobCompletionService>.Instance,
                backendFactory: factory.Object, spoolmanService: spoolman.Object, sequenceAllocator: new DbOutboxSequenceAllocator()))
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        using var consumer = new BackendControlCommandConsumerService(
            provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<BackendControlCommandConsumerService>.Instance, clock);
        try
        {
            await consumer.RecoverStaleLeasesAsync(default);
            race.BeforeOrphanCommit.Should().BeNull();
            peer.Should().NotBeNull();
            if (expected == PrintJobStatus.Queued)
            {
                (await db.PrintJobs.AsNoTracking().SingleAsync()).Status.Should().Be(PrintJobStatus.Printing);
                (await db.PrinterDispatchStates.AsNoTracking().SingleAsync()).ActiveDispatchAttemptId.Should().Be(attemptId);
                (await receipts.AnyAsync(c => c.Status == QueueOutboxEventStatus.Processing &&
                    c.PayloadJson.Contains("\"cancellationObserved\":true"))).Should().BeTrue();
            }
        }
        finally
        {
            bool rejected = retirement == "late-rejection";
            peerReply.SetResult(rejected ? BackendControlOutcome.Rejected("rejected", "Rejected") : BackendControlOutcome.Accepted());
            if (peer is not null)
            {
                (await peer.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeAssignableTo<ObjectResult>().Which.StatusCode.Should().Be(rejected ? 502 : 200);
            }
        }

        clock.Advance(TimeSpan.FromMinutes(6));
        await consumer.RecoverStaleLeasesAsync(default);
        await consumer.ProcessPendingAsync(default);
        printers.Verify(p => p.ExecuteControlAsync(fixture.PrinterId, BackendControlOperation.Abort, It.IsAny<CancellationToken>()),
            Times.Exactly(2));
        await using AppDbContext check = CreateContext();
        if (retirement == "late-rejection")
        {
            spoolman.Verify(s => s.ConsumeFilamentAsync(SpoolId, 12.5, It.IsAny<CancellationToken>()), Times.Once);
        }

        if (expected == PrintJobStatus.Queued)
        {
            await AssertAbortedOnceAsync(check, fixture.JobId, attemptId);
            return;
        }

        (await check.PrintJobs.SingleAsync()).Status.Should().Be(expected);
        (await check.PrinterDispatchStates.SingleAsync()).ActiveDispatchAttemptId.Should().BeNull();
        string terminal = expected == PrintJobStatus.Completed ? DispatchClaimService.EventTypeJobCompleted : DispatchClaimService.EventTypeJobFailed;
        (await check.QueueDispatchOutbox.CountAsync(c => c.AttemptId == attemptId && c.EventType == terminal)).Should().Be(1);
        (await check.QueueDispatchOutbox.AnyAsync(c => c.EventType == QueueLifecycleEventWriter.EventTypeJobAborted)).Should().BeFalse();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalCallback_OwnerChangesDuringSpoolman_OnlyOriginalAttemptSettlesOnce(bool completed, bool replace)
    {
        await using AppDbContext seed = CreateContext();
        (Fixture fixture, Guid attemptId) = await SeedTerminalRaceAsync(seed);
        var backend = new Mock<Farm.Infrastructure.Contracts.Printers.IBackendClient>();
        var usage = backend.As<ISupportsFilamentUsageQuery>();
        usage.Setup(q => q.GetLastJobFilamentUsageGramsAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(12.5);
        var factory = new Mock<IBackendClientFactory>();
        factory.Setup(f => f.GetClient(It.IsAny<int>())).Returns(backend.Object);
        var spoolman = new Mock<ISpoolmanService>();
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var loaded = new TaskCompletionSource<SpoolmanSpoolDto?>(TaskCreationOptions.RunContinuationsAsynchronously);
        spoolman.Setup(s => s.GetSpoolByIdAsync(SpoolId, It.IsAny<CancellationToken>()))
            .Callback(() => reading.TrySetResult()).Returns(loaded.Task);
        spoolman.Setup(s => s.ConsumeFilamentAsync(SpoolId, 12.5, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        await using AppDbContext callback = CreateContext();
        var completion = new PrintJobCompletionService(callback, CreateHubContext(), NullLogger<PrintJobCompletionService>.Instance,
            backendFactory: factory.Object, spoolmanService: spoolman.Object, sequenceAllocator: new DbOutboxSequenceAllocator());
        var observation = new PrinterTerminalObservation("race.gcode");
        Task<bool> terminal = completed
            ? completion.MarkCurrentJobAsCompletedAsync(fixture.PrinterId, "complete", observation)
            : completion.MarkCurrentJobAsFailedAsync(fixture.PrinterId, "heater error", observation);
        Guid replacementId = Guid.NewGuid();
        long queueRevision;
        try
        {
            await reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
            callback.Database.CurrentTransaction.Should().BeNull("network I/O must not hold the printer write lock");
            await using AppDbContext writer = CreateContext();
            PrinterDispatchState owner = await writer.PrinterDispatchStates.SingleAsync();
            owner.ActiveDispatchAttemptId.Should().Be(attemptId);
            owner.QueueRevision++;
            queueRevision = owner.QueueRevision;
            if (replace)
            {
                // Same job and filename, different attempt: re-running filename matching alone is unsafe.
                writer.QueueDispatchAttempts.Add(new QueueDispatchAttempt
                {
                    Id = replacementId,
                    PrintJobId = fixture.JobId,
                    PrinterId = fixture.PrinterId,
                    PrinterConfigRevision = 1,
                    AttemptNumber = 2,
                    ActorSubject = "operator-2",
                    StartPathKind = "Manual",
                    ClaimedAtUtc = DateTime.UtcNow,
                    BackendAcceptedAtUtc = DateTime.UtcNow,
                    Outcome = DispatchAttemptOutcome.Accepted,
                    BackendFileName = "race.gcode",
                    BackendJobId = "replacement-uid",
                    BackendCallPhase = DispatchBackendCallPhase.PostAccept,
                    UpdatedAtUtc = DateTime.UtcNow,
                });
                owner.ActiveDispatchAttemptId = replacementId;
            }

            await writer.SaveChangesAsync();
        }
        finally
        {
            loaded.SetResult(new SpoolmanSpoolDto(SpoolId, "PLA spool", Material, 500, null, false));
        }

        (await terminal.WaitAsync(TimeSpan.FromSeconds(10))).Should().Be(!replace);
        await callback.SaveChangesAsync(); // A declined callback must not leave stale mutations for the next save.
        usage.Verify(q => q.GetLastJobFilamentUsageGramsAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        spoolman.Verify(s => s.ConsumeFilamentAsync(It.IsAny<int>(), It.IsAny<double>(), It.IsAny<CancellationToken>()),
            replace ? Times.Never : Times.Once);
        await using AppDbContext check = CreateContext();
        PrinterDispatchState state = await check.PrinterDispatchStates.SingleAsync();
        state.QueueRevision.Should().Be(queueRevision);
        state.ActiveDispatchAttemptId.Should().Be(replace ? replacementId : null);
        state.ActiveJobId.Should().Be(replace ? fixture.JobId : null);
        PrintJob job = await check.PrintJobs.SingleAsync();
        job.Status.Should().Be(replace ? PrintJobStatus.Printing : completed ? PrintJobStatus.Completed : PrintJobStatus.Failed);
        job.CompletedCopies.Should().Be(!replace && completed ? 1 : 0);
        (await check.Set<PrintJobToolheadUsage>().CountAsync(u => u.PrintJobId == fixture.JobId && u.IsFilamentUsageAuthoritative))
            .Should().Be(replace ? 0 : 1);
        List<QueueDispatchOutbox> events = await check.QueueDispatchOutbox.Where(e =>
            e.EventType == DispatchClaimService.EventTypeJobCompleted || e.EventType == DispatchClaimService.EventTypeJobFailed).ToListAsync();
        events.Should().HaveCount(replace ? 0 : 1);
        (await check.QueueOperationAudits.CountAsync(a => a.Operation == QueueAuditOperations.DispatchRelease))
            .Should().Be(replace ? 0 : 1);
        if (replace)
        {
            job.ActualFilamentUsage.Should().BeNull();
            job.ActualEndTime.Should().BeNull();
            job.FailureReason.Should().BeNull();
            return;
        }

        job.ActualFilamentUsage.Should().Be(12.5);
        job.ActualEndTime.Should().NotBeNull();
        events.Single().AttemptId.Should().Be(attemptId);
        events.Single().EventType.Should().Be(completed ? DispatchClaimService.EventTypeJobCompleted : DispatchClaimService.EventTypeJobFailed);
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task TerminalCallback_ProtectedPrinterApiKey_QueriesFilamentUsageWithPlaintextKey()
    {
        DirectoryInfo keys = Directory.CreateTempSubdirectory("pf-completion-keys-");
        try
        {
            var protector = new Farm.Infrastructure.Services.Security.SensitiveDataProtector(
                Microsoft.AspNetCore.DataProtection.DataProtectionProvider.Create(keys),
                NullLogger<Farm.Infrastructure.Services.Security.SensitiveDataProtector>.Instance);
            await using AppDbContext seed = CreateContext();
            (Fixture fixture, _) = await SeedTerminalRaceAsync(seed);
            Printer printer = await seed.Printers.SingleAsync(p => p.Id == fixture.PrinterId);
            printer.ApiKey = protector.Protect("backfilled-key");
            await seed.SaveChangesAsync();

            var backend = new Mock<Farm.Infrastructure.Contracts.Printers.IBackendClient>();
            var usage = backend.As<ISupportsFilamentUsageQuery>();
            PrinterCredential? sent = null;
            usage.Setup(q => q.GetLastJobFilamentUsageGramsAsync(It.IsAny<string>(), It.IsAny<PrinterCredential?>(), It.IsAny<CancellationToken>()))
                .Callback<string, PrinterCredential?, CancellationToken>((_, credential, _) => sent = credential)
                .ReturnsAsync(12.5);
            var factory = new Mock<IBackendClientFactory>();
            factory.Setup(f => f.GetClient(It.IsAny<int>())).Returns(backend.Object);
            var spoolman = new Mock<ISpoolmanService>();
            spoolman.Setup(s => s.GetSpoolByIdAsync(SpoolId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new SpoolmanSpoolDto(SpoolId, "PLA spool", Material, 500, null, false));
            spoolman.Setup(s => s.ConsumeFilamentAsync(SpoolId, 12.5, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            await using AppDbContext callback = CreateContext();
            var completion = new PrintJobCompletionService(callback, CreateHubContext(), NullLogger<PrintJobCompletionService>.Instance,
                backendFactory: factory.Object, spoolmanService: spoolman.Object, sequenceAllocator: new DbOutboxSequenceAllocator(),
                sensitiveDataProtector: protector);

            (await completion.MarkCurrentJobAsCompletedAsync(fixture.PrinterId, "complete", new PrinterTerminalObservation("race.gcode")))
                .Should().BeTrue();

            sent.Should().NotBeNull();
            sent!.ApiKey.Should().Be("backfilled-key", "a backfilled key must be decrypted before it is sent to the printer");
        }
        finally
        {
            keys.Delete(recursive: true);
        }
    }

    private static PrintJobCompletionService CreateCompletionService(AppDbContext db)
    {
        // Minimal hub mock: BroadcastJobQueueUpdateAsync wraps hub calls in try-catch so
        // a non-null stub that does nothing is sufficient for completion tests.
        var hubClientsMock = new Mock<IHubClients>();
        var groupProxy = new Mock<IClientProxy>();
        hubClientsMock.Setup(c => c.Group(It.IsAny<string>())).Returns(groupProxy.Object);
        hubClientsMock.Setup(c => c.All).Returns(groupProxy.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.Setup(h => h.Clients).Returns(hubClientsMock.Object);

        return new PrintJobCompletionService(
            db,
            hub.Object,
            NullLogger<PrintJobCompletionService>.Instance,
            sequenceAllocator: new DbOutboxSequenceAllocator());
    }

    private async Task<(Fixture Fixture, Guid AttemptId)>
        SeedUnknownReconciliationAttemptAsync(
            string? backendJobId,
            PrinterBackend? backend = null,
            int copies = 1)
    {
        await using AppDbContext db = CreateContext();
        Fixture fixture = await SeedCalibrationAsync(db, withAck: true, copies: copies);
        DispatchClaimService claimService = CreateClaim(
            db,
            DispatchTestDoubles.OnlineIdleReader(fixture.PrinterId));
        DispatchClaimResult claim = await claimService.AcquireClaimAsync(
            new DispatchClaimRequest(
                fixture.JobId,
                fixture.PrinterId,
                "operator-1",
                "Manual",
                fixture.AckKey,
                null,
                null));
        claim.Success.Should().BeTrue(claim.ErrorDetail);
        claim.Attempt!.BackendJobId = backendJobId;
        if (backend.HasValue)
        {
            Printer printer = await db.Printers.SingleAsync(
                candidate => candidate.Id == fixture.PrinterId);
            printer.Backend = (int)backend.Value;
        }

        await db.SaveChangesAsync();
        (await claimService.RecordBackendCallStartedAsync(claim.Attempt.Id))
            .Should().BeTrue();
        (await claimService.RecordUnknownOutcomeAsync(
            claim.Attempt.Id,
            "response lost")).Should().BeTrue();
        return (fixture, claim.Attempt.Id);
    }

    private static Mock<IPrintersService> CreateQuiescentHistoryProbe(
        Guid printerId,
        string backendJobId,
        HistoryListProbeResult? historyProbe)
    {
        var printers = new Mock<IPrintersService>();
        printers.Setup(service => service.GetStatusDtoAsync(
                printerId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                printerId,
                IsOnline: true,
                State: "idle"));
        printers.Setup(service => service.ProbeHistoryJobAsync(
                printerId,
                backendJobId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryJobProbeResult.NotFound());
        printers.Setup(service => service.ProbeHistoryListAsync(
                printerId,
                It.IsAny<int?>(),
                It.IsAny<int?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<DateTime?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(historyProbe!);
        return printers;
    }

    private static PrintersService CreateConcreteHistoryPrintersService(
        AppDbContext db,
        Printer printer,
        ISupportsHistory? historyClient,
        IPrintersRepository? repositoryOverride = null,
        ISupportsControlOperations? control = null,
        IPrinterStatusClient? backendStatus = null)
    {
        var printersRepository = new Mock<IPrintersRepository>();
        printersRepository.Setup(repository => repository.FindByIdAsync(
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()))
            .Returns((Guid id, CancellationToken ct) => db.Printers.SingleOrDefaultAsync(p => p.Id == id, ct));
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(work => work.Printers).Returns(repositoryOverride ?? printersRepository.Object);

        var capabilityFactory = new Mock<IBackendCapabilityFactory>();
        if (control is not null)
        {
            capabilityFactory.Setup(factory => factory.TryGetControlOperationsClientTyped(
                (PrinterBackend)printer.Backend, out control)).Returns(true);
        }

        if (historyClient is null)
        {
            ISupportsHistory? unsupported = null;
            capabilityFactory.Setup(factory => factory.TryGetHistoryClientTyped(
                    (PrinterBackend)printer.Backend,
                    out unsupported))
                .Returns(false);
        }
        else
        {
            ISupportsHistory? supported = historyClient;
            capabilityFactory.Setup(factory => factory.TryGetHistoryClientTyped(
                    (PrinterBackend)printer.Backend,
                    out supported))
                .Returns(true);
        }

        var statusClient = new Mock<IPrinterStatusClient>();
        statusClient.Setup(client => client.GetPrinterStatusAsync(
                printer,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PrinterStatusDto(
                printer.Id,
                IsOnline: true,
                State: "idle"));
        var statusFactory = new Mock<IPrinterStatusClientFactory>();
        statusFactory.Setup(factory => factory.GetStatusClient(printer.Backend))
            .Returns(backendStatus ?? statusClient.Object);

        return new PrintersService(
            unitOfWork.Object,
            db,
            Mock.Of<IBackendClientFactory>(),
            capabilityFactory.Object,
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            statusFactory.Object,
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<ISpoolmanService>(),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>());
    }

    private static PrintersService CreateConcreteUploadPrintersService(
        AppDbContext db,
        Printer printer,
        ISupportsUploadAndPrint uploadClient)
    {
        var printersRepository = new Mock<IPrintersRepository>();
        printersRepository.Setup(repository => repository.FindByIdAsync(
                printer.Id,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(printer);
        var unitOfWork = new Mock<IUnitOfWork>();
        unitOfWork.Setup(work => work.Printers).Returns(printersRepository.Object);
        var capabilityFactory = new Mock<IBackendCapabilityFactory>();
        ISupportsUploadAndPrint? supported = uploadClient;
        capabilityFactory.Setup(factory => factory.TryGetUploadAndPrintClientTyped(
                (PrinterBackend)printer.Backend,
                out supported))
            .Returns(true);

        return new PrintersService(
            unitOfWork.Object,
            db,
            Mock.Of<IBackendClientFactory>(),
            capabilityFactory.Object,
            Mock.Of<Farm.Infrastructure.Services.Catalog.ICatalogService>(),
            Mock.Of<IHttpClientFactory>(),
            NullLogger<PrintersService>.Instance,
            Mock.Of<IPrinterStatusBroadcaster>(),
            Mock.Of<IMultiPrinterStatusCoordinator>(),
            Mock.Of<IPrinterStatusClientFactory>(),
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<Farm.Infrastructure.Services.Locations.ILocationService>(),
            Mock.Of<Farm.Infrastructure.Services.Security.ISensitiveDataProtector>(),
            Mock.Of<ISpoolmanService>(),
            Mock.Of<Farm.Infrastructure.Services.Cameras.IGo2RtcService>(),
            Mock.Of<IStoragePathService>(),
            Mock.Of<Farm.Infrastructure.Services.Spoolman.IFilamentCoverageSpoolResolver>());
    }

    private static HttpResponseMessage JsonResponse(string payload) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(
                payload,
                Encoding.UTF8,
                "application/json"),
        };

    private static int ReadQueryInt(HttpRequestMessage request, string name)
    {
        string value = request.RequestUri!.Query
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Single(parts => string.Equals(parts[0], name, StringComparison.Ordinal))[1];
        return int.Parse(value, CultureInfo.InvariantCulture);
    }

    private sealed class HistoryAuthorityHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responseFactory)
        : HttpMessageHandler
    {
        public List<string> RequestPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestPaths.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(responseFactory(request));
        }
    }

    private sealed class AsyncMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    private async Task AssertAuthoritativeAbsenceReleasedAsync(
        Fixture fixture,
        Guid attemptId)
    {
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.SingleAsync(
            candidate => candidate.Id == attemptId);
        PrintJob job = await db.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        BedClearCommandRecord acknowledgement =
            await db.BedClearCommandRecords.SingleAsync(
                candidate => candidate.DispatchAttemptId == attemptId);
        QueueDispatchOutbox startCommand =
            await db.QueueDispatchOutbox.SingleAsync(
                candidate =>
                    candidate.EventType ==
                        BedClearAcknowledgementService.BackendStartCommandEventType &&
                    candidate.AttemptId == attemptId);

        attempt.Outcome.Should().Be(DispatchAttemptOutcome.FailedBeforeStart);
        attempt.ErrorCode.Should().Be("reconciliation_absent");
        attempt.RequiresReconciliation.Should().BeFalse();
        attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Terminal);
        job.Status.Should().Be(PrintJobStatus.Assigned);
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        acknowledgement.Status.Should().Be(BedClearCommandStatus.Rejected);
        startCommand.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        startCommand.FailureCode.Should().Be("reconciliation_absent");
        (await db.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType ==
                DispatchClaimService.EventTypeReconciliationAbsent &&
            candidate.AttemptId == attemptId)).Should().BeTrue();
    }

    private async Task AssertReconciledTerminalAsync(
        Fixture fixture,
        Guid attemptId,
        PrintJobStatus expectedStatus,
        string expectedEventType,
        string? expectedFailureCode)
    {
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.SingleAsync(
            candidate => candidate.Id == attemptId);
        PrintJob job = await db.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        BedClearCommandRecord acknowledgement =
            await db.BedClearCommandRecords.SingleAsync(
                candidate => candidate.DispatchAttemptId == attemptId);

        attempt.Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
        attempt.RequiresReconciliation.Should().BeFalse();
        attempt.BackendCallPhase.Should().Be(DispatchBackendCallPhase.Terminal);
        attempt.ErrorCode.Should().Be(expectedFailureCode);
        job.Status.Should().Be(expectedStatus);
        state.ActiveJobId.Should().BeNull();
        state.ActiveDispatchAttemptId.Should().BeNull();
        acknowledgement.Status.Should().Be(BedClearCommandStatus.Accepted);
        QueueDispatchOutbox terminalEvent = await db.QueueDispatchOutbox.SingleAsync(
            candidate =>
                candidate.EventType == expectedEventType &&
                candidate.AttemptId == attemptId);
        terminalEvent.FailureCode.Should().Be(expectedFailureCode);
        if (expectedStatus != PrintJobStatus.Completed)
        {
            (await db.QueueDispatchOutbox.AnyAsync(candidate =>
                candidate.EventType == DispatchClaimService.EventTypeJobCompleted &&
                candidate.AttemptId == attemptId)).Should().BeFalse();
        }
    }

    private async Task AssertIndeterminateFencesAsync(
        Fixture fixture,
        Guid attemptId)
    {
        await using AppDbContext db = CreateContext();
        QueueDispatchAttempt attempt = await db.QueueDispatchAttempts.SingleAsync(
            candidate => candidate.Id == attemptId);
        PrintJob job = await db.PrintJobs.SingleAsync(
            candidate => candidate.Id == fixture.JobId);
        PrinterDispatchState state = await db.PrinterDispatchStates.SingleAsync(
            candidate => candidate.PrinterId == fixture.PrinterId);
        BedClearCommandRecord acknowledgement =
            await db.BedClearCommandRecords.SingleAsync(
                candidate => candidate.DispatchAttemptId == attemptId);
        QueueDispatchOutbox startCommand =
            await db.QueueDispatchOutbox.SingleAsync(
                candidate =>
                    candidate.EventType ==
                        BedClearAcknowledgementService.BackendStartCommandEventType &&
                    candidate.AttemptId == attemptId);

        attempt.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
        attempt.RequiresReconciliation.Should().BeTrue();
        attempt.BackendCallPhase.Should().Be(
            DispatchBackendCallPhase.AwaitingReconciliation);
        attempt.AcknowledgementIdempotencyKey.Should().Be(fixture.AckKey);
        job.Status.Should().Be(PrintJobStatus.Starting);
        state.ActiveJobId.Should().Be(fixture.JobId);
        state.ActiveDispatchAttemptId.Should().Be(attemptId);
        state.PhysicalControlCommandId.Should().Be(attemptId);
        state.PhysicalControlAttemptId.Should().Be(attemptId);
        state.PhysicalControlOperation.Should().Be("start");
        state.PhysicalControlRequiresReconciliation.Should().BeTrue();
        acknowledgement.Status.Should().Be(BedClearCommandStatus.Unknown);
        startCommand.Status.Should().BeOneOf(
            QueueOutboxEventStatus.Pending,
            QueueOutboxEventStatus.Processing);
        startCommand.CompletedAtUtc.Should().BeNull();
        startCommand.FailureCode.Should().NotBe("reconciliation_absent");
        (await db.QueueDispatchOutbox.AnyAsync(candidate =>
            candidate.EventType ==
                DispatchClaimService.EventTypeReconciliationAbsent &&
            candidate.AttemptId == attemptId)).Should().BeFalse();
    }

    private async Task RunReconciliationAsync(
        IPrintersService printers,
        TimeProvider? timeProvider = null,
        BackendTimeoutSettings? settings = null,
        CancellationToken ct = default)
    {
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers)
            .BuildServiceProvider();
        await using (provider)
        {
            using var reconciler = new QueueReconciliationService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<QueueReconciliationService>.Instance,
                timeProvider,
                settings is null ? null : Options.Create(settings));
            await reconciler.ReconcileStaleAttemptsAsync(ct);
        }
    }

    private async Task ProcessControlCommandsAsync(IPrintersService printers)
    {
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddSingleton(printers)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendControlCommandConsumerService>.Instance);
            await consumer.ProcessPendingAsync(CancellationToken.None);
        }
    }

    [Fact]
    [Trait("Category", "DbHeavy")]
    public async Task RunCycle_StaleSettlementFailure_DoesNotStarveOtherPrinters()
    {
        Guid poisonedPrinterId;
        Guid stalePrinterId;
        Guid pendingPrinterId;
        Guid poisonedCommandId = Guid.NewGuid();
        Guid staleCommandId = Guid.NewGuid();
        Guid pendingCommandId = Guid.NewGuid();
        Guid pendingJobId = Guid.NewGuid();
        Guid blockedCommandId = Guid.NewGuid();
        await using (AppDbContext seed = CreateContext())
        {
            poisonedPrinterId = (await SeedCalibrationArtifactOnlyAsync(seed)).PrinterId;
            Printer template = await seed.Printers.SingleAsync();
            Printer stalePrinter = BuildPrinter(template.ManufacturerId, template.ModelId);
            stalePrinter.Name = "Stale Printer";
            Printer pendingPrinter = BuildPrinter(template.ManufacturerId, template.ModelId);
            pendingPrinter.Name = "Pending Printer";
            stalePrinterId = stalePrinter.Id;
            pendingPrinterId = pendingPrinter.Id;
            seed.Printers.AddRange(stalePrinter, pendingPrinter);

            Guid poisonedAttemptId = Guid.NewGuid();
            Guid staleAttemptId = Guid.NewGuid();
            Guid pendingAttemptId = Guid.NewGuid();
            Guid blockedJobId = Guid.NewGuid();
            Guid blockedAttemptId = Guid.NewGuid();
            seed.PrintJobs.Add(new PrintJob
            {
                Id = pendingJobId,
                Name = "pending.gcode",
                AssignedPrinterId = pendingPrinterId,
                Status = PrintJobStatus.Printing,
                Copies = 1,
            });

            // The poisoned printer runs a different attempt: its stale command is rejected, and a
            // pending command for the live attempt must wait behind the retained barrier.
            PrinterDispatchState poisonedState = await seed.PrinterDispatchStates.SingleAsync(s => s.PrinterId == poisonedPrinterId);
            poisonedState.ActiveJobId = blockedJobId;
            poisonedState.ActiveDispatchAttemptId = blockedAttemptId;
            poisonedState.PhysicalControlCommandId = poisonedCommandId;
            poisonedState.PhysicalControlAttemptId = poisonedAttemptId;
            seed.PrinterDispatchStates.AddRange(
                new PrinterDispatchState
                {
                    PrinterId = stalePrinterId,
                    PhysicalControlCommandId = staleCommandId,
                    PhysicalControlAttemptId = staleAttemptId,
                },
                new PrinterDispatchState
                {
                    PrinterId = pendingPrinterId,
                    ActiveJobId = pendingJobId,
                    ActiveDispatchAttemptId = pendingAttemptId,
                });
            await seed.SaveChangesAsync();

            DateTime staleAt = DateTime.UtcNow.AddHours(-1);
            await using var transaction = await seed.Database.BeginTransactionAsync();
            async Task AddCommandAsync(
                Guid id, Guid printerId, Guid jobId, Guid attemptId, QueueOutboxEventStatus status,
                DateTime? lastAttempted, string? failureCode = null, string? lastError = null)
            {
                seed.QueueDispatchOutbox.Add(new QueueDispatchOutbox
                {
                    Id = id,
                    Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(seed),
                    AggregateType = nameof(PrintJob),
                    AggregateId = jobId,
                    PrinterId = printerId,
                    AttemptId = attemptId,
                    EventType = BackendControlCommandConsumerService.EventType,
                    SchemaVersion = "1",
                    PayloadJson = JsonSerializer.Serialize(new
                    {
                        jobId,
                        printerId,
                        attemptId,
                        operation = "pause",
                        actorSubject = "operator-1",
                    }),
                    Status = status,
                    FailureCode = failureCode,
                    LastError = lastError,
                    LastAttemptedAtUtc = lastAttempted,
                    CreatedAtUtc = staleAt,
                });
            }

            // "abort_in_flight" sorts the poisoned command first in the stale scan.
            await AddCommandAsync(poisonedCommandId, poisonedPrinterId, Guid.NewGuid(), poisonedAttemptId,
                QueueOutboxEventStatus.Processing, staleAt, "abort_in_flight", "poison");
            await AddCommandAsync(staleCommandId, stalePrinterId, Guid.NewGuid(), staleAttemptId,
                QueueOutboxEventStatus.Processing, staleAt);
            await AddCommandAsync(pendingCommandId, pendingPrinterId, pendingJobId, pendingAttemptId,
                QueueOutboxEventStatus.Pending, null);
            await AddCommandAsync(blockedCommandId, poisonedPrinterId, blockedJobId, blockedAttemptId,
                QueueOutboxEventStatus.Pending, null);
            await seed.SaveChangesAsync();
            await transaction.CommitAsync();

            await seed.Database.ExecuteSqlRawAsync("""
                CREATE TRIGGER poison_settlement BEFORE UPDATE ON QueueDispatchOutbox
                WHEN OLD.LastError = 'poison'
                BEGIN SELECT RAISE(ABORT, 'settlement rejected'); END;
                """);
        }

        var printers = new Mock<IPrintersService>(MockBehavior.Strict);
        printers.Setup(p => p.ExecuteControlAsync(pendingPrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()))
            .ReturnsAsync(BackendControlOutcome.Accepted());
        var cancelDuringSettlement = new CancelOnOutboxUpdateInterceptor();
        var logger = new RecordingConsumerLogger();
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options
                .UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"))
                .AddInterceptors(cancelDuringSettlement))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
            .AddSingleton(printers.Object)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                logger);
            await consumer.RunCycleAsync(CancellationToken.None);
            await consumer.RunCycleAsync(CancellationToken.None);

            // A permanently failing settlement logs at Error once, then quietly retries.
            logger.Entries.Where(e => e.Level == LogLevel.Error).Should().ContainSingle()
                .Which.Exception.Should().BeOfType<DbUpdateException>();
            logger.Entries.Should().Contain(e => e.Level == LogLevel.Debug && e.Exception is DbUpdateException);

            // Shutdown arriving mid-settlement must escape the per-command boundary.
            using var shutdown = new CancellationTokenSource();
            cancelDuringSettlement.Arm(shutdown);
            int loggedBefore = logger.Entries.Count;
            await consumer.Awaiting(c => c.RunCycleAsync(shutdown.Token))
                .Should().ThrowAsync<OperationCanceledException>();
            cancelDuringSettlement.Fired.Should().BeTrue();
            logger.Entries.Should().HaveCount(loggedBefore);
        }

        await using AppDbContext after = CreateContext();
        QueueDispatchOutbox poisoned = await after.QueueDispatchOutbox.AsNoTracking().SingleAsync(c => c.Id == poisonedCommandId);
        poisoned.Status.Should().Be(QueueOutboxEventStatus.Processing);
        poisoned.LastError.Should().Be("poison");
        (await after.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == poisonedPrinterId))
            .PhysicalControlCommandId.Should().Be(poisonedCommandId);

        QueueDispatchOutbox blocked = await after.QueueDispatchOutbox.AsNoTracking().SingleAsync(c => c.Id == blockedCommandId);
        blocked.Status.Should().Be(QueueOutboxEventStatus.Pending);
        blocked.FailureCode.Should().Be("physical_control_fence_conflict");

        QueueDispatchOutbox stale = await after.QueueDispatchOutbox.AsNoTracking().SingleAsync(c => c.Id == staleCommandId);
        stale.Status.Should().Be(QueueOutboxEventStatus.DeadLettered);
        stale.FailureCode.Should().Be("control_attempt_fence_conflict");
        (await after.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == stalePrinterId))
            .PhysicalControlCommandId.Should().BeNull();

        (await after.QueueDispatchOutbox.AsNoTracking().SingleAsync(c => c.Id == pendingCommandId))
            .Status.Should().Be(QueueOutboxEventStatus.Published);
        (await after.PrintJobs.AsNoTracking().SingleAsync(j => j.Id == pendingJobId))
            .Status.Should().Be(PrintJobStatus.Paused);
        (await after.PrinterDispatchStates.AsNoTracking().SingleAsync(s => s.PrinterId == pendingPrinterId))
            .PhysicalControlCommandId.Should().BeNull();
        printers.Verify(p => p.ExecuteControlAsync(pendingPrinterId, BackendControlOperation.Pause, It.IsAny<CancellationToken>()), Times.Once);
        printers.VerifyNoOtherCalls();
    }

    private sealed class CancelOnOutboxUpdateInterceptor : DbCommandInterceptor
    {
        private CancellationTokenSource? _shutdown;

        public bool Fired { get; private set; }

        public void Arm(CancellationTokenSource shutdown) => _shutdown = shutdown;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await CancelIfSettlingAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await CancelIfSettlingAsync(command);
            return result;
        }

        private async Task CancelIfSettlingAsync(DbCommand command)
        {
            if (_shutdown is { } shutdown && command.CommandText.Contains("UPDATE \"QueueDispatchOutbox\"", StringComparison.Ordinal))
            {
                _shutdown = null;
                Fired = true;
                await shutdown.CancelAsync();
                shutdown.Token.ThrowIfCancellationRequested();
            }
        }
    }

    private sealed class RecordingConsumerLogger : ILogger<BackendControlCommandConsumerService>
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception));
    }

    private async Task ReconcileControlCommandsAsync(IPrintersService printers)
    {
        ServiceProvider provider = new ServiceCollection()
            .AddDbContext<AppDbContext>(options => options.UseSqlite(
                _connectionString,
                sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite")))
            .AddScoped<IDbOutboxSequenceAllocator, DbOutboxSequenceAllocator>()
            .AddScoped<IPrintJobCompletionService>(s => CreateCompletionService(s.GetRequiredService<AppDbContext>()))
            .AddSingleton(printers)
            .BuildServiceProvider();
        await using (provider)
        {
            var consumer = new BackendControlCommandConsumerService(
                provider.GetRequiredService<IServiceScopeFactory>(),
                NullLogger<BackendControlCommandConsumerService>.Instance);
            await consumer.RecoverStaleLeasesAsync(CancellationToken.None);
        }
    }

    private static PrintJobManagementService CreateManagementService(
        AppDbContext db,
        IPrintersService? printers = null,
        IStoragePathService? storage = null,
        IPrinterStatusSnapshotReader? statusReader = null,
        TimeProvider? timeProvider = null) =>
        new(
            new EfPrintJobManagementRepository(db, timeProvider),
            NullLogger<PrintJobManagementService>.Instance,
            printers ?? Mock.Of<IPrintersService>(),
            storage ?? Mock.Of<IStoragePathService>(),
            CreateHubContext(),
            Mock.Of<IStoredFileOperationsService>(),
            Mock.Of<IPrinterStatusCacheReader>(),
            dispatchClaimService: CreateClaim(
                db,
                statusReader ?? DispatchTestDoubles.NoTelemetryReader()),
            appDbContext: db,
            outboxSequenceAllocator: new DbOutboxSequenceAllocator(),
            queuePositionAllocator: new QueuePositionAllocator(db),
            timeProvider: timeProvider);

    private static IHubContext<PrinterHub> CreateHubContext()
    {
        var client = new Mock<IClientProxy>();
        client.Setup(proxy => proxy.SendCoreAsync(
                It.IsAny<string>(),
                It.IsAny<object?[]>(),
                It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubClients>();
        clients.Setup(value => value.Group(It.IsAny<string>()))
            .Returns(client.Object);
        clients.SetupGet(value => value.All).Returns(client.Object);
        var hub = new Mock<IHubContext<PrinterHub>>();
        hub.SetupGet(value => value.Clients).Returns(clients.Object);
        return hub.Object;
    }

    private static BedClearAcknowledgementService CreateBedClearAcknowledgementService(
        AppDbContext db,
        Guid printerId) =>
        new(
            db,
            new DbOutboxSequenceAllocator(),
            DispatchTestDoubles.OnlineIdleReader(printerId),
            NullLogger<BedClearAcknowledgementService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier());

    private OperatorPrintControlService CreateOperatorControls(
        Guid printerId, IPrintersService printers, TimeProvider clock, IDbOutboxSequenceAllocator? allocator = null,
        IInterceptor? race = null)
    {
        var access = new Mock<IQueueResourceAuthorizationService>();
        access.Setup(a => a.CanAccessPrinterAsync(
            It.IsAny<ClaimsPrincipal>(), printerId, PrinterGroupAccessLevel.View, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        var contexts = new Mock<IDbContextFactory<AppDbContext>>();
        contexts.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => race is null ? CreateContext() : CreateContext(race));
        return new OperatorPrintControlService(
            contexts.Object, printers, access.Object, allocator ?? new DbOutboxSequenceAllocator(), NullLogger<OperatorPrintControlService>.Instance, clock);
    }

    // Existing durable rows still need to be drained safely after an upgrade.
    private static Task SeedLegacyControlAsync(PrintJobManagementService management, PrintJob job, bool abort = false)
    {
        string etag = Convert.ToBase64String(job.RowVersion!);
        return abort
            ? management.AbortPrintAsync(job.Id.ToString(), CalibrationOwnerId.ToString(), etag)
            : management.CancelJobAsync(job.Id.ToString(), CalibrationOwnerId.ToString(), etag);
    }

    private static JobQueueController CreateJobQueueController(
        IPrintJobManagementService management,
        IBedClearAcknowledgementService acknowledgement,
        AppDbContext db,
        IJobDispatchService? dispatch = null,
        OperatorPrintControlService? controls = null)
    {
        var controller = new JobQueueController(
            Mock.Of<IJobQueueService>(),
            management,
            Mock.Of<IPrintJobCompletionService>(),
            dispatch ?? Mock.Of<IJobDispatchService>(),
            Mock.Of<IBatchDispatchService>(),
            acknowledgement,
            Mock.Of<IPrinterStatusCacheReader>(),
            Mock.Of<IPrintFarmerTelemetryService>(),
            Mock.Of<Farm.Infrastructure.Services.PartsInventory.IPartHarvestService>(),
            Mock.Of<Farm.Infrastructure.Services.OperatorFeatures.IOperatorFeatureGate>(),
            NullLogger<JobQueueController>.Instance,
            db,
            operatorControls: controls);
        controller.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(
                    new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, CalibrationOwnerId.ToString())],
                        "test")),
            },
        };
        return controller;
    }

    private static void SetAcknowledgementHeaders(
        JobQueueController controller,
        byte[] jobRowVersion,
        byte[] dispatchStateRowVersion,
        string idempotencyKey)
    {
        controller.Request.Headers.IfMatch =
            $"\"{Convert.ToBase64String(jobRowVersion)}\"";
        controller.Request.Headers["X-Dispatch-State-If-Match"] =
            $"\"{Convert.ToBase64String(dispatchStateRowVersion)}\"";
        controller.Request.Headers["Idempotency-Key"] = idempotencyKey;
    }

    private static string? ReadResponseProperty(ObjectResult response, string name) =>
        response.Value?.GetType().GetProperty(name)?.GetValue(response.Value) as string;

    private AppDbContext CreateContext(params IInterceptor[] interceptors)
    {
        DbContextOptionsBuilder<AppDbContext> builder =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"));
        if (interceptors.Length > 0)
        {
            builder.AddInterceptors(interceptors);
        }

        DbContextOptions<AppDbContext> opts = builder.Options;
        var ctx = new AppDbContext(opts);
        ctx.Database.ExecuteSqlRaw("PRAGMA foreign_keys = OFF;");
        return ctx;
    }

    private ServiceProvider CreateBackendStartConsumerProvider(
        IPrintJobManagementService management,
        params IInterceptor[] interceptors) =>
        new ServiceCollection()
            .AddDbContext<AppDbContext>(options =>
            {
                _ = options.UseSqlite(
                    _connectionString,
                    sqlite => sqlite.MigrationsAssembly("Farm.Migrations.Sqlite"));
                if (interceptors.Length > 0)
                {
                    options.AddInterceptors(interceptors);
                }
            })
            .AddSingleton(management)
            .BuildServiceProvider();

    private static PrinterStatusCacheSnapshot FreshPrinterSnapshot(Guid printerId, string state) =>
        new(
            new PrinterStatusDto(printerId, IsOnline: true, State: state),
            DateTime.UtcNow,
            LastSeenAtUtc: DateTime.UtcNow);

    private async Task<IReadOnlyList<(Guid EventId, Guid JobId)>>
        SeedBackendStartCommandsAsync(int count, bool withBedClearRecords = false)
    {
        await using AppDbContext db = CreateContext();
        await db.Database.MigrateAsync();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var commands = new List<(Guid EventId, Guid JobId)>(count);
        var sequenceAllocator = new DbOutboxSequenceAllocator();

        for (int index = 0; index < count; index++)
        {
            Guid eventId = Guid.NewGuid();
            Guid jobId = Guid.NewGuid();
            Guid printerId = Guid.NewGuid();
            commands.Add((eventId, jobId));
            db.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = eventId,
                Sequence = await sequenceAllocator.AllocateAsync(db),
                AggregateType = nameof(PrintJob),
                AggregateId = jobId,
                EventType = BedClearAcknowledgementService.BackendStartCommandEventType,
                SchemaVersion = "1",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    jobId,
                    printerId,
                    actorSubject = "deadline-test",
                    acknowledgementKey = $"deadline-{index}",
                }),
                Status = QueueOutboxEventStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
            });
            if (withBedClearRecords)
            {
                db.BedClearCommandRecords.Add(new BedClearCommandRecord
                {
                    Id = Guid.NewGuid(),
                    PrinterId = printerId,
                    JobId = jobId,
                    IdempotencyKey = $"deadline-{index}",
                    RequestSha256 = new string('a', 64),
                    ActorSubject = "deadline-test",
                    JobRowVersion = [],
                    DispatchStateRowVersion = [],
                    Status = BedClearCommandStatus.Pending,
                    OutboxEventId = eventId,
                    CreatedAtUtc = DateTime.UtcNow,
                    UpdatedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15),
                });
            }
        }

        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        return commands;
    }

    private sealed class ManualTimeProvider : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _utcNow =
            new(2026, 9, 20, 12, 0, 0, TimeSpan.Zero);
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _timestamp;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            _ = timer.Change(dueTime, period);
            return timer;
        }

        public void Advance(TimeSpan elapsed)
        {
            _utcNow += elapsed;
            _timestamp = checked(_timestamp + elapsed.Ticks);
            foreach (ManualTimer timer in _timers.ToArray())
            {
                timer.FireIfDue(_timestamp);
            }
        }

        private void Remove(ManualTimer timer) => _timers.Remove(timer);

        private sealed class ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state) : ITimer
        {
            private long? _dueTimestamp;
            private TimeSpan _period = Timeout.InfiniteTimeSpan;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                _dueTimestamp = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : checked(owner._timestamp + dueTime.Ticks);
                _period = period;
                return true;
            }

            public void Dispose()
            {
                _dueTimestamp = null;
                owner.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            public void FireIfDue(long timestamp)
            {
                if (_dueTimestamp is not long dueTimestamp || timestamp < dueTimestamp)
                {
                    return;
                }

                _dueTimestamp = _period == Timeout.InfiniteTimeSpan
                    ? null
                    : checked(timestamp + _period.Ticks);
                callback(state);
            }
        }
    }

    private sealed class LostRegistrationAckInterceptor(CancellationTokenSource? request) : DbTransactionInterceptor
    {
        public bool Thrown { get; private set; }

        public override Task TransactionCommittedAsync(
            DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (!Thrown)
            {
                Thrown = true;
                request?.Cancel();
                throw new OperationCanceledException("Registration commit acknowledgement lost.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class OrphanRaceInterceptor(AbortRaceInterceptor race, Func<Task<bool>>? ready = null) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (race.BeforeOrphanCommit is { } abort && (ready is null || await ready()))
            {
                race.BeforeOrphanCommit = null;
                await abort();
            }

            return result;
        }
    }

    private sealed class AbortRaceInterceptor : DbCommandInterceptor
    {
        public Func<Task>? BeforeJobRead { get; set; }
        public Func<Task>? BeforeMarkerWrite { get; set; }
        public Func<Task>? BeforeHistoryProtection { get; set; }
        public Func<Task>? BeforeWatermark { get; set; }
        public bool GrantSerialized { get; private set; }
        private DbTransaction? _printerLock;
        public Func<Task>? BeforeHistoryLoad { get; set; }
        public bool WaitForNextHistoryItem { get; set; }
        public Func<Task>? BeforeOrphanCommit { get; set; }
        private bool _readExclusions;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("PayloadJson", StringComparison.Ordinal))
            {
                if (BeforeHistoryProtection is { } settle)
                {
                    BeforeHistoryProtection = null;
                    await settle();
                }

                _readExclusions = true;
                return result;
            }

            if (_readExclusions && BeforeHistoryLoad is { } abort && command.CommandText.Contains("FROM \"PrintJobs\"", StringComparison.Ordinal) &&
                (!WaitForNextHistoryItem || command.Parameters.Cast<DbParameter>().Any(p => p.Value is "other")))
            {
                BeforeHistoryLoad = null;
                await abort();
            }

            if (BeforeJobRead is { } run && command.CommandText.Contains("FROM \"PrintJobs\"", StringComparison.Ordinal))
            {
                BeforeJobRead = null;
                await run();
            }

            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("UPDATE \"Printers\"", StringComparison.Ordinal))
            {
                _printerLock = command.Transaction;
            }

            if (BeforeWatermark is { } boundary && command.CommandText.StartsWith("UPDATE \"PrinterServiceState\"", StringComparison.Ordinal))
            {
                BeforeWatermark = null;
                GrantSerialized = _printerLock is not null && ReferenceEquals(_printerLock, command.Transaction);
                await boundary();
            }

            if (BeforeMarkerWrite is { } run && command.CommandText.Contains("PayloadJson", StringComparison.Ordinal))
            {
                BeforeMarkerWrite = null;
                await run();
            }

            return result;
        }
    }

    private sealed class DeadlineSaveChangesInterceptor(ManualTimeProvider clock)
        : SaveChangesInterceptor
    {
        private bool _armed;

        public bool InitiallyCancelled { get; private set; }

        public bool CancelledOneTickBeforeDeadline { get; private set; }

        public bool CancelledAtDeadline { get; private set; }

        public void Arm() => _armed = true;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (!_armed)
            {
                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }

            _armed = false;
            InitiallyCancelled = cancellationToken.IsCancellationRequested;
            clock.Advance(TimeSpan.FromSeconds(4) - TimeSpan.FromTicks(1));
            CancelledOneTickBeforeDeadline = cancellationToken.IsCancellationRequested;
            clock.Advance(TimeSpan.FromTicks(1));
            CancelledAtDeadline = cancellationToken.IsCancellationRequested;
            cancellationToken.ThrowIfCancellationRequested();
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class ThrowOnceConcurrencySaveInterceptor
        : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource<bool> _triggered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _hasThrown;

        public Task Triggered => _triggered.Task;

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _hasThrown, 1) == 0)
            {
                _triggered.TrySetResult(true);
                throw new DbUpdateConcurrencyException(
                    "Simulated concurrent dispatch-state revision change.");
            }

            return base.SavingChangesAsync(
                eventData,
                result,
                cancellationToken);
        }
    }

    private static DispatchClaimService CreateClaim(
        AppDbContext db,
        IPrinterStatusSnapshotReader reader,
        IPrinterTelemetryFreshnessPolicy? telemetryFreshnessPolicy = null,
        TimeProvider? timeProvider = null,
        ILogger<DispatchClaimService>? logger = null) =>
        new(
            db,
            reader,
            new DbOutboxSequenceAllocator(),
            logger ?? NullLogger<DispatchClaimService>.Instance,
            telemetryFreshnessPolicy ??
                DispatchTestDoubles.TelemetryFreshnessPolicy(),
            DispatchTestDoubles.ValidByteIntegrityVerifier(),
            timeProvider: timeProvider);

    /// <summary>Fails the first printer-level bed-clear confirmation lookup.</summary>
    private sealed class FailFirstConfirmationLookupInterceptor : DbCommandInterceptor
    {
        public int Failures { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Failures == 0 &&
                command.CommandText.Contains("BedClearEvaluations", StringComparison.Ordinal) &&
                command.CommandText.Contains("ConfirmsPrinterBedClear", StringComparison.Ordinal))
            {
                Failures++;
                throw new InvalidOperationException("confirmation lookup unavailable");
            }

            return ValueTask.FromResult(result);
        }
    }

    /// <summary>Cancels a token as soon as a transaction commits.</summary>
    private sealed class CancelOnCommitInterceptor(CancellationTokenSource cancellation) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(
            DbTransaction transaction,
            TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        }
    }

    /// <summary>Captures log messages with their structured fields.</summary>
    private sealed class StructuredLogCapture<T> : ILogger<T>
    {
        private readonly List<(string Message, IReadOnlyDictionary<string, object?> Fields)> _entries = [];

        public IReadOnlyList<(string Message, IReadOnlyDictionary<string, object?> Fields)> Entries => _entries;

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
            Dictionary<string, object?> fields = state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : [];
            _entries.Add((formatter(state, exception), fields));
        }
    }

    /// <summary>Captures bed-clear rejection logs; can fail them to simulate a diagnosis failure.</summary>
    private sealed class BedClearClaimLogger : ILogger<DispatchClaimService>
    {
        private readonly List<IReadOnlyDictionary<string, object?>> _rejections = [];

        public bool ThrowOnRejection { get; init; }

        public int DiagnosisFailures { get; private set; }

        public IReadOnlyList<IReadOnlyDictionary<string, object?>> Rejections => _rejections;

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
            string message = formatter(state, exception);
            if (message.StartsWith("BedClearConfirmationDiagnosisFailed", StringComparison.Ordinal))
            {
                DiagnosisFailures++;
                return;
            }

            if (!message.StartsWith("BedClearConfirmationRejected", StringComparison.Ordinal))
            {
                return;
            }

            if (ThrowOnRejection)
            {
                throw new InvalidOperationException("Simulated diagnostics failure.");
            }

            _rejections.Add(state is IEnumerable<KeyValuePair<string, object?>> values
                ? values.ToDictionary(pair => pair.Key, pair => pair.Value)
                : new Dictionary<string, object?>());
        }
    }

    private static JobQueueService CreateQueueService(AppDbContext db) =>
        new(
            new EfQueueRepository(db),
            new DirectQueueDataService(db),
            NullLogger<JobQueueService>.Instance,
            db: db,
            sequenceAllocator: new DbOutboxSequenceAllocator(),
            positionAllocator: new QueuePositionAllocator(db));

    private sealed class CancelAfterCommittedClaimService(
        DispatchClaimService inner,
        ManualTimeProvider clock) : IDispatchClaimService
    {
        public int AcquireClaimCount { get; private set; }

        public bool CancellationObserved { get; private set; }

        public async Task<DispatchClaimResult> AcquireClaimAsync(
            DispatchClaimRequest request,
            CancellationToken ct = default)
        {
            AcquireClaimCount++;
            DispatchClaimResult result = await inner.AcquireClaimAsync(request, ct);
            result.Success.Should().BeTrue(result.ErrorDetail);
            clock.Advance(BackendStartCommandConsumerService.IterationDeadline);
            CancellationObserved = ct.IsCancellationRequested;
            throw new OperationCanceledException(ct);
        }

        public Task<DispatchClaimResult> AcquireAdHocClaimAsync(
            AdHocDispatchClaimRequest request,
            CancellationToken ct = default) =>
            inner.AcquireAdHocClaimAsync(request, ct);

        public Task<bool> RecordBackendCallStartedAsync(
            Guid attemptId,
            CancellationToken ct = default) =>
            inner.RecordBackendCallStartedAsync(attemptId, ct);

        public Task<bool> ReleaseClaimOnKnownFailureAsync(
            Guid attemptId,
            string errorCode,
            string errorDetail,
            CancellationToken ct = default) =>
            inner.ReleaseClaimOnKnownFailureAsync(
                attemptId,
                errorCode,
                errorDetail,
                ct);

        public Task<bool> ReleaseClaimOnBackendRejectionAsync(
            Guid attemptId,
            UploadAndPrintStage failedStage,
            UploadAndPrintFailureReason failureReason,
            CancellationToken ct = default) =>
            inner.ReleaseClaimOnBackendRejectionAsync(attemptId, failedStage, failureReason, ct);

        public Task<bool> RecordBackendAcceptedAsync(
            Guid attemptId,
            string? backendJobId,
            CancellationToken ct = default) =>
            inner.RecordBackendAcceptedAsync(attemptId, backendJobId, ct);

        public Task<bool> RecordBackendAcceptedAsync(
            Guid attemptId,
            string? backendJobId,
            string? backendFileIdentity,
            CancellationToken ct = default) =>
            inner.RecordBackendAcceptedAsync(
                attemptId,
                backendJobId,
                backendFileIdentity,
                ct);

        public Task<bool> RecordUnknownOutcomeAsync(
            Guid attemptId,
            string errorDetail,
            CancellationToken ct = default) =>
            inner.RecordUnknownOutcomeAsync(attemptId, errorDetail, ct);

        public Task<DispatchExceptionDisposition> RecordDispatchExceptionAsync(
            Guid attemptId,
            string failureCode,
            CancellationToken ct = default) =>
            inner.RecordDispatchExceptionAsync(attemptId, failureCode, ct);

        public Task<bool> RecordPostAcceptCompletedAsync(
            Guid attemptId,
            CancellationToken ct = default) =>
            inner.RecordPostAcceptCompletedAsync(attemptId, ct);
    }

    /// <summary>
    /// Minimal <see cref="IQueueDataService"/> that reads straight from the migrated
    /// database, so the production <see cref="JobQueueService"/> logic runs unmodified
    /// without pulling in the full unit-of-work/DI graph.
    /// </summary>
    private sealed class DirectQueueDataService(AppDbContext db) : IQueueDataService
    {
        public Task<List<Printer>> GetAvailablePrintersAsync(CancellationToken ct) =>
            db.Printers.Include(p => p.Toolheads).Where(p => p.IsEnabled && p.IsAvailable).ToListAsync(ct);

        public Task<List<Printer>> GetCompatiblePrintersAsync(string modelNameOrAlias, CancellationToken ct) =>
            GetAvailablePrintersAsync(ct);

        public async Task<List<Printer>> GetPrintersMatchingModelAsync(string modelNameOrAlias, CancellationToken ct)
        {
            string normalizedSearch = NormalizeModelName(modelNameOrAlias);
            List<Printer> printers = await db.Printers
                .Include(p => p.Model)
                    .ThenInclude(model => model!.Aliases)
                .ToListAsync(ct);
            return printers.Where(printer =>
                printer.Model is not null &&
                (NormalizeModelName(printer.Model.Name ?? string.Empty) == normalizedSearch ||
                 printer.Model.Aliases?.Any(alias =>
                     NormalizeModelName(alias.SlicerModelName ?? string.Empty) == normalizedSearch) == true))
                .ToList();
        }

        private static string NormalizeModelName(string name) =>
            name.ToLowerInvariant().Replace('-', ' ').Replace('_', ' ').Trim();

        public Task<List<PrintJob>> GetPrintJobsForPrinterAsync(Guid printerId, CancellationToken ct) =>
            db.PrintJobs
                .Where(j => j.AssignedPrinterId == printerId)
                .OrderByPriorityDescending()
                .ToListAsync(ct);

        public Task<List<IdleWindowJobInput>> GetIdleWindowJobInputsAsync(IReadOnlyCollection<Guid> printerIds, CancellationToken ct) =>
            new EfQueueRepository(db).GetIdleWindowJobInputsAsync(printerIds, ct);

        public Task<PrintJob?> GetCurrentJobForPrinterAsync(Guid printerId, CancellationToken ct) =>
            db.PrintJobs.FirstOrDefaultAsync(
                j => j.AssignedPrinterId == printerId &&
                     (j.Status == PrintJobStatus.Printing || j.Status == PrintJobStatus.Starting),
                ct);

        public Task<GcodeFile?> GetGcodeFileAsync(Guid id, CancellationToken ct) =>
            db.GcodeFiles.FirstOrDefaultAsync(g => g.Id == id, ct);

        public Task<PrintJob?> GetPrintJobByIdAsync(Guid id, CancellationToken ct) =>
            db.PrintJobs
                .Include(j => j.GcodeFile)
                .Include(j => j.AssignedPrinter)
                .FirstOrDefaultAsync(j => j.Id == id, ct);

        public Task<int> CountQueuedJobsForPrinterAsync(Guid printerId, CancellationToken ct) =>
            db.PrintJobs.CountAsync(
                j => j.AssignedPrinterId == printerId &&
                     (j.Status == PrintJobStatus.Queued || j.Status == PrintJobStatus.Assigned),
                ct);

        public async Task<int> GetNextQueuePositionAsync(Guid printerId, CancellationToken ct)
        {
            List<int> positions = await db.PrintJobs
                .Where(j => j.AssignedPrinterId == printerId)
                .Select(j => j.QueuePosition)
                .ToListAsync(ct);

            return positions.Count == 0 ? 1 : positions.Max() + 1;
        }

        public Task<List<PrintJob>> GetAllPrintJobsAsync(CancellationToken ct) =>
            db.PrintJobs.Include(j => j.GcodeFile).Include(j => j.AssignedPrinter).ToListAsync(ct);

        public async Task<int> GetNextGlobalQueuePositionAsync(CancellationToken ct)
        {
            List<int> positions = await db.PrintJobs.Select(j => j.QueuePosition).ToListAsync(ct);
            return positions.Count == 0 ? 1 : positions.Max() + 1;
        }

        public Task<int> CountActiveJobsUsingGcodeAsync(Guid gcodeFileId, CancellationToken ct) =>
            db.PrintJobs.CountAsync(
                j => j.GcodeFileId == gcodeFileId &&
                     (j.Status == PrintJobStatus.Queued ||
                      j.Status == PrintJobStatus.Assigned ||
                      j.Status == PrintJobStatus.Starting ||
                      j.Status == PrintJobStatus.Printing),
                ct);

        public Task<List<PrintJob>> GetPrintJobsForPrintersAsync(IEnumerable<Guid> printerIds, CancellationToken ct)
        {
            List<Guid> ids = printerIds.ToList();
            return db.PrintJobs
                .Where(j => j.AssignedPrinterId != null && ids.Contains(j.AssignedPrinterId.Value))
                .OrderByPriorityDescending()
                .ToListAsync(ct);
        }
    }

    private async Task<Fixture> SeedCalibrationArtifactOnlyAsync(
        AppDbContext db,
        PrinterBackend? backend = null,
        PrinterCredential? credential = null)
    {
        await db.Database.MigrateAsync();

        var folder = new FolderNode
        {
            Id = Guid.NewGuid(),
            Path = "/",
            FolderType = "gcode",
        };
        db.Set<FolderNode>().Add(folder);

        var mfr = new Manufacturer { Id = Guid.NewGuid(), Name = $"Mfr-{Guid.NewGuid():N}" };
        db.Manufacturers.Add(mfr);
        var mdl = new PrinterModel { Id = Guid.NewGuid(), ManufacturerId = mfr.Id, Name = $"Mdl-{Guid.NewGuid():N}" };
        db.PrinterModels.Add(mdl);

        GcodeFile gcode = BuildPromotedArtifact();
        gcode.FolderId = folder.Id;
        gcode.PrinterModelId = mdl.Id;
        db.GcodeFiles.Add(gcode);

        Printer printer = BuildPrinter(mfr.Id, mdl.Id);
        if (backend.HasValue)
        {
            printer.Backend = (int)backend.Value;
            printer.Credential = credential;
        }

        var toolhead = new Toolhead
        {
            Id = Guid.NewGuid(),
            PrinterId = printer.Id,
            Name = "Primary",
            Index = 0,
            IsPrimary = true,
            NozzleDiameter = 0.4,
            CurrentSpoolId = SpoolId,
            CurrentMaterial = Material,
        };
        printer.Toolheads.Add(toolhead);
        db.Printers.Add(printer);
        db.PrinterDispatchStates.Add(new PrinterDispatchState { PrinterId = printer.Id });
        var spool = new Spool
        {
            Id = Guid.NewGuid(),
            Material = Material,
            Sku = "PLA-TEST-SKU",
            LotNumber = "LOT-TEST",
            WeightGrams = 1000,
            InUse = true,
            AssignedPrinterId = printer.Id,
        };
        db.Spools.Add(spool);

        db.CalibrationProjects.Add(new CalibrationProject
        {
            Id = gcode.CalibrationProjectId!.Value,
            OwnerUserId = CalibrationOwnerId,
            Name = "Production calibration",
            PrinterId = printer.Id,
            SelectedToolheadId = toolhead.Id,
            SelectedToolheadIndex = toolhead.Index,
            FilamentProvider = "local",
            FilamentProductId = "pla",
            FilamentProductName = "PLA",
            FilamentMaterial = Material,
            FilamentSku = "PLA-TEST-SKU",
            LocalSpoolId = spool.Id,
            FilamentSnapshotJson = """{"material":"PLA"}""",
        });
        db.CalibrationAttempts.Add(new CalibrationAttempt
        {
            Id = gcode.CalibrationAttemptId!.Value,
            ProjectId = gcode.CalibrationProjectId.Value,
            SpecificationSha256 = gcode.SpecificationSha256!,
        });
        db.CalibrationOrchestrations.Add(new CalibrationOrchestration
        {
            Id = gcode.CalibrationOrchestrationId!.Value,
            ProjectId = gcode.CalibrationProjectId.Value,
            AttemptId = gcode.CalibrationAttemptId.Value,
            SpecificationSha256 = gcode.SpecificationSha256,
            SliceJobId = gcode.SourceSliceJobId,
            GcodeFileId = gcode.Id,
        });

        await db.SaveChangesAsync();
        return new Fixture(printer.Id, Guid.Empty, gcode.Id, string.Empty);
    }

    private static async Task<Guid> SeedTerminalPrintAsync(AppDbContext db, Fixture fixture, DateTime endedAtUtc)
    {
        var jobId = Guid.NewGuid();
        db.PrintJobs.Add(new PrintJob
        {
            Id = jobId,
            Name = "previous-print",
            GcodeFileId = fixture.GcodeId,
            AssignedPrinterId = fixture.PrinterId,
            Status = PrintJobStatus.Completed,
            Priority = (int)PrintJobPriority.Normal,
            JobKind = JobKind.Standard,
            Copies = 1,
            ActualStartTime = endedAtUtc.AddHours(-1),
            ActualEndTime = endedAtUtc,
            CreatedAt = endedAtUtc.AddHours(-2),
            UpdatedAt = endedAtUtc,
            QueuedAt = endedAtUtc.AddHours(-2),
        });
        await db.SaveChangesAsync();
        return jobId;
    }

    private static async Task SeedBedClearEvaluationAsync(
        AppDbContext db,
        Fixture fixture,
        string actorSubject,
        DateTime acknowledgedAtUtc,
        Guid? confirmedAfterPrintJobId,
        bool confirmsPrinterBedClear = true)
    {
        db.BedClearEvaluations.Add(new BedClearEvaluation
        {
            Id = Guid.NewGuid(),
            PrinterId = fixture.PrinterId,
            AcknowledgedBySubject = actorSubject,
            AcknowledgedAtUtc = acknowledgedAtUtc,
            CreatedAtUtc = acknowledgedAtUtc,
            ConfirmsPrinterBedClear = confirmsPrinterBedClear,
            ConfirmedAfterPrintJobId = confirmedAfterPrintJobId,
        });
        await db.SaveChangesAsync();
    }

    private static IPrinterStatusSnapshotReader CompleteReader(
        Guid printerId,
        DateTime stateEpochStartedAtUtc,
        string state = "Complete",
        int ageSeconds = 5,
        bool online = true,
        string? rawActivityState = null)
    {
        var snapshot = new PrinterStatusSnapshot(
            new PrinterStatusDto(Id: printerId, IsOnline: online, State: state)
            {
                RawActivityState = rawActivityState,
            },
            DateTime.UtcNow.AddSeconds(-ageSeconds),
            DateTime.UtcNow.AddSeconds(-ageSeconds),
            "test",
            stateEpochStartedAtUtc);
        var reader = new Mock<IPrinterStatusSnapshotReader>();
        reader.Setup(candidate => candidate.GetStatusSnapshot(printerId)).Returns(snapshot);
        return reader.Object;
    }

    private static async Task SetPrimaryToolheadSpoolAsync(AppDbContext db, Guid printerId, int spoolId)
    {
        Toolhead primary = await db.Toolheads.SingleAsync(
            candidate => candidate.PrinterId == printerId && candidate.IsPrimary);
        primary.CurrentSpoolId = spoolId;

        // Spool writes modify the printer row, advancing its RowVersion so previously reviewed
        // filament evidence is fenced (toolhead rows are not revisioned themselves).
        Printer printer = await db.Printers.SingleAsync(candidate => candidate.Id == printerId);
        db.Entry(printer).Property(candidate => candidate.CurrentMaterial).IsModified = true;
    }

    private async Task<Fixture> SeedStandardJobAsync(AppDbContext db)
    {
        Fixture artifact = await SeedCalibrationArtifactOnlyAsync(db);
        GcodeFile gcode = await db.GcodeFiles.SingleAsync(
            candidate => candidate.Id == artifact.GcodeId);
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "standard-dispatch",
            GcodeFileId = gcode.Id,
            AssignedPrinterId = artifact.PrinterId,
            CreatorSubject = CalibrationOwnerId.ToString(),
            Status = PrintJobStatus.Assigned,
            Priority = (int)PrintJobPriority.Normal,
            QueuePosition = 1,
            JobKind = JobKind.Standard,
            Copies = 1,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        db.PrintJobs.Add(job);
        db.QueuePositionStates.Add(new QueuePositionState
        {
            ScopeId = artifact.PrinterId,
            NextPosition = job.QueuePosition,
        });
        await db.SaveChangesAsync();
        return new Fixture(artifact.PrinterId, job.Id, artifact.GcodeId, string.Empty);
    }

    private async Task<Fixture> SeedCalibrationAsync(
        AppDbContext db,
        bool withAck,
        PrinterBackend? backend = null,
        PrinterCredential? credential = null,
        int copies = 1,
        JobKind jobKind = JobKind.Standard)
    {
        Fixture baseFixture = await SeedCalibrationArtifactOnlyAsync(
            db,
            backend,
            credential);

        GcodeFile gcode = await db.GcodeFiles.SingleAsync(g => g.Id == baseFixture.GcodeId);
        Printer printer = await db.Printers
            .Include(candidate => candidate.Toolheads)
            .SingleAsync(candidate => candidate.Id == baseFixture.PrinterId);
        Spool spool = await db.Spools.SingleAsync(
            candidate => candidate.AssignedPrinterId == baseFixture.PrinterId);
        Toolhead toolhead = printer.Toolheads.Single();
        string snapshotSha256 = new('6', 64);
        Guid snapshotId = Guid.NewGuid();

        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = "calibration",
            GcodeFileId = gcode.Id,
            AssignedPrinterId = baseFixture.PrinterId,
            Status = PrintJobStatus.Assigned,
            Priority = (int)PrintJobPriority.High,
            QueuePosition = 1,
            JobKind = jobKind,
            Copies = copies,
            RequiredFirmwareFamily = PrinterFirmwareFamily.Klipper,
            RequiredGcodeDialect = PrinterGcodeDialect.Klipper,
            RequiredSlicerEngine = "OrcaSlicer",
            RequiredSlicerDistribution = "upstream",
            RequiredSlicerVersion = "2.3.0",
            RequiredSlicerContainerDigest = gcode.SlicerContainerDigest,
            PinnedPrinterConfigRevision = 1,
            GcodeContentSha256 = gcode.ContentSha256,
            PinnedGcodeFileSizeBytes = gcode.FileSizeBytes,
            SpecificationSha256 = gcode.SpecificationSha256,
            MachineProfileSha256 = gcode.MachineProfileSha256,
            ProcessProfileSha256 = gcode.ProcessProfileSha256,
            FilamentProfileSha256 = gcode.FilamentProfileSha256,
            PrinterConfigSnapshotSha256 = snapshotSha256,
            PinnedPrinterModelId = printer.ModelId,
            PinnedToolheadId = toolhead.Id,
            PinnedToolheadIndex = toolhead.Index,
            PinnedSpoolId = spool.Id,
            PinnedFilamentSku = "PLA-TEST-SKU",
            PinnedFilamentLotNumber = "LOT-TEST",
            FilamentSnapshotSha256 = ComputeSha256("""{"material":"PLA"}"""),
            SourceModelSha256 = new string('8', 64),
            CalibrationManifestSha256 = gcode.CalibrationManifestSha256,
            RequiredNozzleDiameter = 0.4m,
            RequiredCapabilities = [],
            PinnedObjectDimensionX = gcode.ObjectDimensionX,
            PinnedObjectDimensionY = gcode.ObjectDimensionY,
            PinnedObjectDimensionZ = gcode.ObjectDimensionZ,
            EstimatedFilamentUsage = gcode.EstimatedFilamentWeightG,
            FilamentName = "PLA",
            CalibrationProjectId = gcode.CalibrationProjectId,
            CalibrationAttemptId = gcode.CalibrationAttemptId,
            CalibrationOrchestrationId = gcode.CalibrationOrchestrationId,
            CalibrationConfigSnapshotId = snapshotId,
            SourceArtifactId = gcode.SourceArtifactId,
            SliceJobId = gcode.SourceSliceJobId,
            SpoolmanSpoolId = SpoolId,
            RequiredMaterialType = Material,
            IdempotencyScope = "prod-scope",
            IdempotencyKey = Guid.NewGuid().ToString(),
            IdempotencyRequestSha256 = new string('f', 64),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
            QueuedAt = DateTime.UtcNow,
        };
        db.PrintJobs.Add(job);
        db.QueuePositionStates.Add(new QueuePositionState
        {
            ScopeId = baseFixture.PrinterId,
            NextPosition = job.QueuePosition,
        });
        await db.SaveChangesAsync();

        const string AckKey = "prod-ack-key";
        if (withAck)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            PrinterDispatchState state = await db.PrinterDispatchStates
                .SingleAsync(s => s.PrinterId == baseFixture.PrinterId);
            state.AcknowledgedJobId = job.Id;
            state.AcknowledgedAtUtc = DateTime.UtcNow;
            state.AcknowledgedBySubject = "operator-1";
            state.AcknowledgementIdempotencyKey = AckKey;
            state.AcknowledgementExpiresAtUtc = DateTime.UtcNow.AddMinutes(15);
            state.AcknowledgedJobRowVersion = job.RowVersion;
            state.AcknowledgedQueueRevision = state.QueueRevision;
            state.AcknowledgedPrinterConfigRevision = printer.ConfigurationRevision;
            Guid commandId = Guid.NewGuid();
            db.BedClearCommandRecords.Add(new BedClearCommandRecord
            {
                Id = Guid.NewGuid(),
                PrinterId = printer.Id,
                JobId = job.Id,
                IdempotencyKey = AckKey,
                RequestSha256 = new string('a', 64),
                ActorSubject = "operator-1",
                JobRowVersion = job.RowVersion ?? [],
                DispatchStateRowVersion = state.RowVersion ?? [],
                QueueRevision = state.QueueRevision,
                PrinterConfigRevision = printer.ConfigurationRevision,
                Status = BedClearCommandStatus.Pending,
                OutboxEventId = commandId,
                CreatedAtUtc = DateTime.UtcNow,
                UpdatedAtUtc = DateTime.UtcNow,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(15),
            });
            db.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = commandId,
                Sequence = await new DbOutboxSequenceAllocator().AllocateAsync(db),
                AggregateType = nameof(PrintJob),
                AggregateId = job.Id,
                PrinterId = printer.Id,
                ProjectId = job.CalibrationProjectId,
                JobStatus = job.Status.ToString(),
                JobKind = job.JobKind?.ToString(),
                EventType = BedClearAcknowledgementService.BackendStartCommandEventType,
                SchemaVersion = "1",
                PayloadJson = JsonSerializer.Serialize(new
                {
                    jobId = job.Id,
                    printerId = printer.Id,
                    actorSubject = "operator-1",
                    acknowledgementKey = AckKey,
                }),
                Status = QueueOutboxEventStatus.Pending,
                CreatedAtUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
        }

        return baseFixture with { JobId = job.Id, AckKey = AckKey };
    }

    private static GcodeFile BuildPromotedArtifact() => new()
    {
        Id = Guid.NewGuid(),
        Name = "calibration.gcode",
        FileName = "calibration.gcode",
        FilePath = "/gcode",
        FileSizeBytes = AuthoritativeGcodeBytes.Length,
        EstimatedFilamentWeightG = 10,
        FileHash = AuthoritativeGcodeSha256,
        IsImmutable = true,
        PromotedAtUtc = DateTime.UtcNow.AddMinutes(-1),
        ContentSha256 = AuthoritativeGcodeSha256,
        SourceArtifactId = Guid.NewGuid(),
        SourceSliceJobId = Guid.NewGuid(),
        SourceModelSha256 = new string('8', 64),
        CalibrationProjectId = Guid.NewGuid(),
        CalibrationAttemptId = Guid.NewGuid(),
        CalibrationOrchestrationId = Guid.NewGuid(),
        CalibrationManifestSha256 = new string('9', 64),
        SpecificationSha256 = new string('b', 64),
        MachineProfileSha256 = new string('c', 64),
        ProcessProfileSha256 = new string('d', 64),
        FilamentProfileSha256 = new string('e', 64),
        SlicerEngineName = "OrcaSlicer",
        SlicerDistribution = "upstream",
        PinnedSlicerVersion = "2.3.0",
        SlicerContainerDigest = "sha256:test",
        FirmwareFamily = nameof(PrinterFirmwareFamily.Klipper),
        GcodeDialect = nameof(PrinterGcodeDialect.Klipper),
        ObjectDimensionX = 20,
        ObjectDimensionY = 20,
        ObjectDimensionZ = 20,
    };

    private static Printer BuildPrinter(Guid manufacturerId, Guid modelId) => new()
    {
        Id = Guid.NewGuid(),
        Name = "Production Printer",
        ServerUrl = $"http://prod-{Guid.NewGuid():N}",
        ManufacturerId = manufacturerId,
        ModelId = modelId,
        IsEnabled = true,
        IsAvailable = true,
        InMaintenance = false,
        FirmwareFamily = PrinterFirmwareFamily.Klipper,
        GcodeDialect = PrinterGcodeDialect.Klipper,
        CalibrationSlicerEngine = "OrcaSlicer",
        CalibrationSlicerDistribution = "upstream",
        CalibrationSlicerVersion = "2.3.0",
        ConfigurationRevision = 1,
        CurrentMaterial = Material,
        MaxBuildVolumeX = 200,
        MaxBuildVolumeY = 200,
        MaxBuildVolumeZ = 200,
    };

    private static string ComputeSha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))
            .ToLowerInvariant();
}
