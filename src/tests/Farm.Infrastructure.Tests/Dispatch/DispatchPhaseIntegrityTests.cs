using Farm.Infrastructure;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Queue;
using Farm.Infrastructure.Services.Queue.Dispatch;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Farm.Infrastructure.Tests.Dispatch;

public sealed class DispatchPhaseIntegrityTests
{
    [Fact]
    public async Task DispatchExceptions_AreClassifiedByDurablePhaseAndRedacted()
    {
        DateTime expectedNow = new(2031, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        FakeTimeProvider clock = new(expectedNow);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>()
                .UseSqlite(connection)
                .Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        ProviderFixture preCall = await SeedFixtureAsync(db, "pre");
        ProviderFixture backendCall = await SeedFixtureAsync(db, "backend");
        ProviderFixture accepted = await SeedFixtureAsync(db, "accepted");
        var snapshots = new Mock<IPrinterStatusSnapshotReader>();
        snapshots.Setup(reader => reader.GetStatusSnapshot(It.IsAny<Guid>()))
            .Returns((Guid printerId) => new PrinterStatusSnapshot(
                new PrinterStatusDto(
                    printerId,
                    IsOnline: true,
                    State: "idle"),
                expectedNow.AddSeconds(-1),
                expectedNow.AddSeconds(-1),
                "test"));
        var service = new DispatchClaimService(
            db,
            snapshots.Object,
            new DbOutboxSequenceAllocator(),
            NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(),
            timeProvider: clock);

        DispatchClaimResult preClaim = await service.AcquireClaimAsync(
            Request(preCall));
        preClaim.Success.Should().BeTrue(preClaim.ErrorDetail);
        DispatchExceptionDisposition preDisposition =
            await service.RecordDispatchExceptionAsync(
                preClaim.Attempt!.Id,
                "secret=/private/path?token=abc");

        DispatchClaimResult backendClaim = await service.AcquireClaimAsync(
            Request(backendCall));
        backendClaim.Success.Should().BeTrue(backendClaim.ErrorDetail);
        (await service.RecordBackendCallStartedAsync(
            backendClaim.Attempt!.Id)).Should().BeTrue();
        DispatchExceptionDisposition backendDisposition =
            await service.RecordDispatchExceptionAsync(
                backendClaim.Attempt.Id,
                "secret=/private/path?token=abc");

        DispatchClaimResult acceptedClaim = await service.AcquireClaimAsync(
            Request(accepted));
        acceptedClaim.Success.Should().BeTrue(acceptedClaim.ErrorDetail);
        (await service.RecordBackendCallStartedAsync(
            acceptedClaim.Attempt!.Id)).Should().BeTrue();
        (await service.RecordBackendAcceptedAsync(
            acceptedClaim.Attempt.Id,
            "provider-job")).Should().BeTrue();
        DispatchExceptionDisposition acceptedDisposition =
            await service.RecordDispatchExceptionAsync(
                acceptedClaim.Attempt.Id,
                "secret=/private/path?token=abc");
        (await service.RecordPostAcceptCompletedAsync(
            acceptedClaim.Attempt.Id)).Should().BeTrue();

        db.ChangeTracker.Clear();
        QueueDispatchAttempt preAttempt = await db.QueueDispatchAttempts
            .SingleAsync(attempt => attempt.Id == preClaim.Attempt.Id);
        QueueDispatchAttempt backendAttempt = await db.QueueDispatchAttempts
            .SingleAsync(attempt => attempt.Id == backendClaim.Attempt.Id);
        QueueDispatchAttempt acceptedAttempt = await db.QueueDispatchAttempts
            .SingleAsync(attempt => attempt.Id == acceptedClaim.Attempt.Id);

        preDisposition.Should().Be(
            DispatchExceptionDisposition.ReleasedBeforeStart);
        preAttempt.Outcome.Should().Be(
            DispatchAttemptOutcome.FailedBeforeStart);
        preAttempt.BackendCallPhase.Should().Be(
            DispatchBackendCallPhase.Terminal);
        backendDisposition.Should().Be(
            DispatchExceptionDisposition.AwaitingReconciliation);
        backendAttempt.Outcome.Should().Be(DispatchAttemptOutcome.Unknown);
        backendAttempt.BackendCallPhase.Should().Be(
            DispatchBackendCallPhase.AwaitingReconciliation);
        acceptedDisposition.Should().Be(
            DispatchExceptionDisposition.Accepted);
        acceptedAttempt.Outcome.Should().Be(DispatchAttemptOutcome.Accepted);
        acceptedAttempt.BackendCallPhase.Should().Be(
            DispatchBackendCallPhase.PostAccept);
        preAttempt.ClaimedAtUtc.Should().Be(expectedNow);
        backendAttempt.BackendCallStartedAtUtc.Should().Be(expectedNow);
        backendAttempt.UpdatedAtUtc.Should().Be(expectedNow);
        List<QueueOperationAudit> audits = await db.QueueOperationAudits.ToListAsync();
        audits.Should().HaveCount(6);
        audits.Should().OnlyContain(audit => audit.OccurredAtUtc == expectedNow);
        new[]
        {
            preAttempt.ErrorDetail,
            backendAttempt.ErrorDetail,
            acceptedAttempt.ErrorDetail,
        }.Should().NotContain(detail => detail != null &&
            (detail.Contains("private", StringComparison.OrdinalIgnoreCase) ||
             detail.Contains("token", StringComparison.OrdinalIgnoreCase)));
    }

    // Anchored to the real wall clock (not a distant future/past date) so that reverting
    // the telemetry freshness check from `_timeProvider.GetUtcNow()` back to
    // `DateTime.UtcNow` cannot accidentally compute a large-magnitude negative age that
    // trivially satisfies `age <= freshnessLimit` regardless of which clock is used. With
    // this anchoring, the "just beyond the limit" case below only passes if the freshness
    // comparison genuinely reads through the injected provider.
    [Fact]
    public async Task AcquireClaimAsync_TelemetryJustWithinFreshnessLimit_Succeeds()
    {
        TimeSpan freshnessLimit = TimeSpan.FromMinutes(1);
        DateTime anchor = DateTime.UtcNow;
        AdvancingFakeTimeProvider clock = new(anchor);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        ProviderFixture fixture = await SeedFixtureAsync(db, "fresh-boundary");
        var snapshots = new Mock<IPrinterStatusSnapshotReader>();
        snapshots.Setup(reader => reader.GetStatusSnapshot(fixture.PrinterId))
            .Returns(new PrinterStatusSnapshot(
                new PrinterStatusDto(fixture.PrinterId, IsOnline: true, State: "idle"),
                anchor,
                anchor,
                "test"));
        var service = new DispatchClaimService(
            db,
            snapshots.Object,
            new DbOutboxSequenceAllocator(),
            NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(freshnessLimit),
            timeProvider: clock);

        // Observation is 1 second inside the freshness limit at claim time.
        clock.Advance(freshnessLimit - TimeSpan.FromSeconds(1));

        DispatchClaimResult result = await service.AcquireClaimAsync(Request(fixture));

        result.Success.Should().BeTrue(result.ErrorDetail);
    }

    [Fact]
    public async Task AcquireClaimAsync_TelemetryJustBeyondFreshnessLimit_FailsAsStale()
    {
        TimeSpan freshnessLimit = TimeSpan.FromMinutes(1);
        DateTime anchor = DateTime.UtcNow;
        AdvancingFakeTimeProvider clock = new(anchor);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        ProviderFixture fixture = await SeedFixtureAsync(db, "stale-boundary");
        var snapshots = new Mock<IPrinterStatusSnapshotReader>();
        snapshots.Setup(reader => reader.GetStatusSnapshot(fixture.PrinterId))
            .Returns(new PrinterStatusSnapshot(
                new PrinterStatusDto(fixture.PrinterId, IsOnline: true, State: "idle"),
                anchor,
                anchor,
                "test"));
        var service = new DispatchClaimService(
            db,
            snapshots.Object,
            new DbOutboxSequenceAllocator(),
            NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(freshnessLimit),
            timeProvider: clock);

        // Observation is 1 second beyond the freshness limit at claim time. If the
        // freshness check is reverted to `DateTime.UtcNow`, the real elapsed time since
        // `anchor` is only the test's own execution time (milliseconds), which is well
        // within the limit, so the claim would incorrectly succeed and this assertion
        // would fail.
        clock.Advance(freshnessLimit + TimeSpan.FromSeconds(1));

        DispatchClaimResult result = await service.AcquireClaimAsync(Request(fixture));

        result.Success.Should().BeFalse();
        result.ErrorCode.Should().Be("telemetry_stale");
    }

    // A finished PrusaLink print reports FINISHED (normalized "Complete") until the operator
    // clears the printer screen. Only a bed-clear-confirmed claim fenced to an armed ready-gate
    // dispatch-state revision may start on that terminal state; every other unsafe or
    // unproven telemetry condition still fails closed.
    [Theory]
    [InlineData("Complete", true, true, AutoDispatchState.PendingReady, false, true, 1, null)]
    [InlineData("complete", true, true, AutoDispatchState.Ready, false, true, 1, null)]
    [InlineData("Complete", true, true, AutoDispatchState.None, true, true, 1, null)]
    [InlineData("Complete", false, true, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Complete", true, false, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Complete", true, true, AutoDispatchState.None, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Complete", true, true, AutoDispatchState.Dismissed, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Printing", true, true, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Paused", true, true, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Error", true, true, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Unknown", true, true, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData(null, true, true, AutoDispatchState.PendingReady, false, true, 1, "printer_busy_telemetry")]
    [InlineData("Complete", true, true, AutoDispatchState.PendingReady, false, false, 1, "printer_offline")]
    [InlineData("Complete", true, true, AutoDispatchState.PendingReady, false, true, 120, "telemetry_stale")]
    public async Task AcquireClaimAsync_CompletedTelemetry_AcceptedOnlyForFencedBedClearConfirmation(
        string? telemetryState,
        bool bedClearConfirmed,
        bool fenceDispatchState,
        AutoDispatchState autoDispatchState,
        bool bedPreConfirmed,
        bool isOnline,
        int observedAgeSeconds,
        string? expectedErrorCode)
    {
        DateTime now = DateTime.UtcNow;
        FakeTimeProvider clock = new(now);
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        DbContextOptions<AppDbContext> options =
            new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using var db = new AppDbContext(options);
        await db.Database.EnsureCreatedAsync();
        ProviderFixture fixture = await SeedFixtureAsync(db, "completed-telemetry");
        PrinterDispatchState dispatchState = await db.PrinterDispatchStates
            .SingleAsync(state => state.PrinterId == fixture.PrinterId);
        dispatchState.AutoDispatchState = autoDispatchState;
        dispatchState.BedPreConfirmed = bedPreConfirmed;
        await db.SaveChangesAsync();
        byte[]? reviewedDispatchVersion = fenceDispatchState
            ? dispatchState.RowVersion?.ToArray()
            : null;
        if (fenceDispatchState)
        {
            reviewedDispatchVersion.Should().NotBeNullOrEmpty();
        }

        DateTime observedAt = now.AddSeconds(-observedAgeSeconds);
        var snapshots = new Mock<IPrinterStatusSnapshotReader>();
        snapshots.Setup(reader => reader.GetStatusSnapshot(fixture.PrinterId))
            .Returns(new PrinterStatusSnapshot(
                new PrinterStatusDto(fixture.PrinterId, IsOnline: isOnline, State: telemetryState),
                observedAt,
                observedAt,
                "test"));
        var service = new DispatchClaimService(
            db,
            snapshots.Object,
            new DbOutboxSequenceAllocator(),
            NullLogger<DispatchClaimService>.Instance,
            DispatchTestDoubles.TelemetryFreshnessPolicy(TimeSpan.FromMinutes(1)),
            timeProvider: clock);

        DispatchClaimResult result = await service.AcquireClaimAsync(new DispatchClaimRequest(
            fixture.JobId,
            fixture.PrinterId,
            Guid.NewGuid().ToString(),
            "BedClearConfirmed",
            null,
            null,
            reviewedDispatchVersion,
            BedClearConfirmed: bedClearConfirmed));

        if (expectedErrorCode is null)
        {
            result.Success.Should().BeTrue(result.ErrorDetail);
        }
        else
        {
            result.Success.Should().BeFalse();
            result.ErrorCode.Should().Be(expectedErrorCode);
        }
    }

    private static DispatchClaimRequest Request(ProviderFixture fixture) =>
        new(
            fixture.JobId,
            fixture.PrinterId,
            Guid.NewGuid().ToString(),
            "PhaseInjection",
            null,
            null,
            null);

    private static async Task<ProviderFixture> SeedFixtureAsync(
        AppDbContext db,
        string suffix)
    {
        DateTime now = new(2031, 4, 5, 6, 7, 8, DateTimeKind.Utc);
        var manufacturer = new Manufacturer
        {
            Id = Guid.NewGuid(),
            Name = $"Phase maker {suffix} {Guid.NewGuid():N}",
        };
        var model = new PrinterModel
        {
            Id = Guid.NewGuid(),
            ManufacturerId = manufacturer.Id,
            Name = $"Phase model {suffix} {Guid.NewGuid():N}",
        };
        var printer = new Printer
        {
            Id = Guid.NewGuid(),
            Name = $"Phase printer {suffix}",
            ServerUrl = $"http://phase-{suffix}-{Guid.NewGuid():N}",
            ManufacturerId = manufacturer.Id,
            ModelId = model.Id,
            IsEnabled = true,
            IsAvailable = true,
            ConfigurationRevision = 1,
        };
        var folder = new FolderNode
        {
            Id = Guid.NewGuid(),
            Path = $"/phase-{suffix}-{Guid.NewGuid():N}",
            FolderType = "gcode",
            CreatedAt = now,
        };
        var gcode = new GcodeFile
        {
            Id = Guid.NewGuid(),
            FolderId = folder.Id,
            Name = $"phase-{suffix}.gcode",
            FileName = $"phase-{suffix}-{Guid.NewGuid():N}.gcode",
            FilePath = folder.Path,
            FileHash = $"{Guid.NewGuid():N}{Guid.NewGuid():N}",
            UploadedAt = now,
        };
        var job = new PrintJob
        {
            Id = Guid.NewGuid(),
            Name = $"Phase job {suffix}",
            GcodeFileId = gcode.Id,
            AssignedPrinterId = printer.Id,
            Status = PrintJobStatus.Assigned,
            JobKind = JobKind.Standard,
            Priority = (int)PrintJobPriority.Normal,
            QueuePosition = Math.Abs(Guid.NewGuid().GetHashCode()),
            CreatedAt = now,
            UpdatedAt = now,
            QueuedAt = now,
        };
        db.AddRange(
            manufacturer,
            model,
            printer,
            folder,
            gcode,
            job,
            new PrinterDispatchState { PrinterId = printer.Id });
        await db.SaveChangesAsync();
        return new ProviderFixture(printer.Id, job.Id);
    }

    private sealed record ProviderFixture(Guid PrinterId, Guid JobId);

    private sealed class FakeTimeProvider(DateTime utcNow) : TimeProvider
    {
        private readonly DateTimeOffset _utcNow = new(utcNow, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;
    }

    private sealed class AdvancingFakeTimeProvider(DateTime utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = new(utcNow, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta) => _utcNow += delta;
    }
}
