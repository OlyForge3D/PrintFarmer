using System.Data.Common;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Gcode.PrinterFiles;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;

namespace Farm.Infrastructure.Tests.Services;

public sealed class PrinterFileLeaseCoordinatorTests
{
    [Theory]
    [InlineData("40001", true)]
    [InlineData("40001", false)]
    [InlineData("40P01", true)]
    [InlineData("23505", false)]
    [InlineData("sqlite_busy", false)]
    [InlineData("concurrency", false)]
    public async Task AcquireAsync_TransactionConflictRetriesFreshContextWithoutLeakingOwnership(string code, bool wrapped)
    {
        await using var fixture = await Fixture.CreateAsync(2);
        List<FaultingDbContext> attempts = fixture.InjectSaveFailures(
            attempt => attempt == 1 ? AcquisitionConflict(code, wrapped) : null);

        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);

        Assert.NotNull(lease);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, db => Assert.True(db.Disposed));
        Assert.Equal(1, lease.Fence);
        await using AppDbContext persisted = fixture.Factory.CreateDbContext();
        PrinterFileScanState state = Assert.Single(await persisted.PrinterFileScanStates.ToArrayAsync());
        PrinterFileIoSlot slot = Assert.Single(await persisted.PrinterFileIoSlots.ToArrayAsync());
        Assert.Equal(lease.OwnerId, state.LeaseOwner);
        Assert.Equal(lease.OwnerId, slot.LeaseOwner);
        Assert.Equal(0, state.ConsecutiveFailures);
    }

    [Fact]
    public async Task AcquireAsync_ExhaustedSerializationConflictsReturnBusyWithoutPersistingFailure()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        List<FaultingDbContext> attempts = fixture.InjectSaveFailures(_ => AcquisitionConflict("40001", true));

        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, true));

        Assert.Equal(PrinterFileLeaseCoordinator.AcquisitionAttempts, attempts.Count);
        Assert.All(attempts, db => Assert.True(db.Disposed));
        await using AppDbContext persisted = fixture.Factory.CreateDbContext();
        Assert.Empty(await persisted.PrinterFileScanStates.ToArrayAsync());
        Assert.Empty(await persisted.PrinterFileIoSlots.ToArrayAsync());
    }

    [Theory]
    [InlineData("23503")]
    [InlineData("08006")]
    public async Task AcquireAsync_NonContentionFailurePropagatesWithoutRetry(string code)
    {
        await using var fixture = await Fixture.CreateAsync(2);
        Exception failure = AcquisitionConflict(code, true);
        List<FaultingDbContext> attempts = fixture.InjectSaveFailures(_ => failure);

        Exception? actual = await Record.ExceptionAsync(() => fixture.Coordinator.TryAcquireAsync(fixture.First, true));

        Assert.Same(failure, actual);
        Assert.True(Assert.Single(attempts).Disposed);
    }

    [Fact]
    public async Task AcquireAsync_CancellationDuringConflictStopsRetry()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        using var cancellation = new CancellationTokenSource();
        List<FaultingDbContext> attempts = fixture.InjectSaveFailures(_ =>
        {
            cancellation.Cancel();
            return AcquisitionConflict("40001", true);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Coordinator.TryAcquireAsync(fixture.First, true, cancellation.Token));

        Assert.True(Assert.Single(attempts).Disposed);
    }

    [Fact]
    public async Task AcquireAsync_DistinctPrintersHoldTwoSlotsAndReducedBudgetBlocksFurtherAcquisition()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await using IPrinterFileLease? first = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        await using IPrinterFileLease? second = await fixture.Coordinator.TryAcquireAsync(fixture.Second, true);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.OwnerId, second.OwnerId);
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            Assert.Equal(2, await db.PrinterFileIoSlots.CountAsync(x => x.LeaseOwner != null));
            AppSettingsEntity policy = await db.AppSettingsEntities.SingleAsync();
            policy.SettingsJson = JsonSerializer.Serialize(new PrinterFileIndexSettings { MaxConcurrentIo = 1 });
            await db.SaveChangesAsync();
        }

        await first.DisposeAsync();
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, true));
        await second.DisposeAsync();
        await using IPrinterFileLease? replacement = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(replacement);
    }

    private static Exception AcquisitionConflict(string code, bool wrapped)
    {
        Exception failure = code switch
        {
            "concurrency" => new DbUpdateConcurrencyException("simulated concurrency conflict"),
            "sqlite_busy" => new DbUpdateException("simulated save conflict", new SqliteException("database is locked", 5)),
            _ => new DbUpdateException("simulated save conflict", new PostgresException("simulated conflict", "ERROR", "ERROR", code)),
        };
        return wrapped ? new InvalidOperationException("An exception has been raised that is likely due to a transient failure.", failure) : failure;
    }

    [Fact]
    public async Task RenewalAsync_UnexpectedFailureCancelsOwnershipAndDisposeDoesNotMaskOutcome()
    {
        await using var fixture = await Fixture.CreateAsync(1);
        IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(lease);
        Mock.Get(fixture.Factory).Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("simulated unexpected context factory failure"));
        TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lease.Token.Register(() => lost.TrySetResult());
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(lease.Token.IsCancellationRequested);
        await lease.DisposeAsync();
    }

    [Fact]
    public async Task AcquireAsync_SharesFiniteSlotsAndExcludesSamePrinter()
    {
        await using var fixture = await Fixture.CreateAsync(1);
        await using IPrinterFileLease? first = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(first);
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, true));
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.Second, true));
        await first.DisposeAsync();
        await using IPrinterFileLease? second = await fixture.Coordinator.TryAcquireAsync(fixture.Second, true);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task AcquireInteractiveAsync_WaitsForBackgroundHolderWithoutInvalidatingItsFence()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await fixture.PrepareFutureScanAsync();
        await using (AppDbContext due = fixture.Factory.CreateDbContext())
        {
            await due.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        IPrinterFileLease? background = await fixture.Coordinator.TryAcquireAsync(fixture.First, false);
        Assert.NotNull(background);
        using var waiterCancellation = new CancellationTokenSource();
        Task<IPrinterFileLease?>? waiting = null;
        bool completed = false;
        try
        {
            // #3911: a single-shot interactive acquisition is refused while enrichment holds the lease.
            Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, true));

            // The first poll records demand once; take the baseline only after that write has committed.
            DateTime started = DateTime.UtcNow;
            waiting = fixture.Coordinator.TryAcquireInteractiveAsync(
                fixture.First, TimeSpan.FromSeconds(20), waiterCancellation.Token);
            (long revision, DateTime? requested) = await fixture.ScanStateDemandAsync(fixture.First);
            for (int poll = 0; poll < 100 && !(requested >= started); poll++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                (revision, requested) = await fixture.ScanStateDemandAsync(fixture.First);
            }

            Assert.True(requested >= started);
            await Task.Delay(TimeSpan.FromSeconds(1));
            Assert.False(waiting.IsCompleted);

            // Repeated polls must not rewrite the scan state: each write advances the revision the holder's renewal
            // compares against, and a concurrent advance would cancel the holder's lease.
            Assert.Equal(revision, (await fixture.ScanStateDemandAsync(fixture.First)).Revision);
            Assert.False(background.Token.IsCancellationRequested);
            await background.DisposeAsync();

            await using IPrinterFileLease? acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(acquired);
            Assert.NotEqual(background.OwnerId, acquired.OwnerId);
            completed = true;
        }
        finally
        {
            // A failed assertion must not leave the waiter polling or a lease renewing past the SQLite teardown.
            await CleanUpInteractiveWaitAsync(
                waiterCancellation, waiting, background, TimeSpan.FromSeconds(20), surfaceErrors: completed);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(PrinterFileLeaseCoordinator.ReleaseAttempts - 1)]
    public async Task DisposeAsync_TransientReleaseConflictRetriesSoWaiterAcquiresPromptly(int conflicts)
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await fixture.PrepareFutureScanAsync();
        await using (AppDbContext due = fixture.Factory.CreateDbContext())
        {
            await due.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        IPrinterFileLease? background = await fixture.Coordinator.TryAcquireAsync(fixture.First, false);
        Assert.NotNull(background);
        using var waiterCancellation = new CancellationTokenSource();
        Task<IPrinterFileLease?>? waiting = null;
        bool completed = false;
        try
        {
            DateTime started = DateTime.UtcNow;
            waiting = fixture.Coordinator.TryAcquireInteractiveAsync(
                fixture.First, TimeSpan.FromSeconds(20), waiterCancellation.Token);
            DateTime? requested = (await fixture.ScanStateDemandAsync(fixture.First)).InteractiveRequestedAtUtc;
            for (int poll = 0; poll < 100 && !(requested >= started); poll++)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100));
                requested = (await fixture.ScanStateDemandAsync(fixture.First)).InteractiveRequestedAtUtc;
            }

            Assert.True(requested >= started);
            Assert.False(waiting.IsCompleted);

            int failed = 0;
            fixture.Commands.Fault = command => IsScanStateRelease(command) && Interlocked.Increment(ref failed) <= conflicts
                ? new SqliteException("database is locked", 5)
                : null;
            await background.DisposeAsync();

            // Without a retry the 45 s lease outlives the waiter's 20 s budget and the waiter gives up empty-handed.
            await using IPrinterFileLease? acquired = await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotNull(acquired);
            Assert.NotEqual(background.OwnerId, acquired.OwnerId);
            Assert.Equal(conflicts + 1, Volatile.Read(ref failed));
            completed = true;
        }
        finally
        {
            fixture.Commands.Fault = null;
            await CleanUpInteractiveWaitAsync(
                waiterCancellation, waiting, background, TimeSpan.FromSeconds(20), surfaceErrors: completed);
        }
    }

    [Theory]
    [InlineData(true, PrinterFileLeaseCoordinator.ReleaseAttempts)]
    [InlineData(false, 1)]
    public async Task DisposeAsync_ReleaseRetriesOnlyConflictsAndStopsAtTheBound(bool conflict, int expectedAttempts)
    {
        await using var fixture = await Fixture.CreateAsync(2);
        IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(lease);
        int attempts = 0;
        fixture.Commands.Fault = command =>
        {
            if (!IsScanStateRelease(command))
            {
                return null;
            }

            Interlocked.Increment(ref attempts);
            return conflict ? new SqliteException("database is locked", 5) : new SqliteException("disk I/O error", 10);
        };

        try
        {
            await lease.DisposeAsync();
        }
        finally
        {
            fixture.Commands.Fault = null;
        }

        Assert.Equal(expectedAttempts, attempts);
        // Every attempt rolled back, so ownership is left for expiry rather than half-released.
        await using AppDbContext db = fixture.Factory.CreateDbContext();
        Assert.Equal(lease.OwnerId, (await db.PrinterFileScanStates.SingleAsync()).LeaseOwner);
        Assert.Equal(lease.OwnerId, (await db.PrinterFileIoSlots.SingleAsync()).LeaseOwner);
    }

    private static bool IsScanStateRelease(DbCommand command) =>
        command.CommandText.Contains("UPDATE \"PrinterFileScanStates\"", StringComparison.Ordinal) &&
        command.CommandText.Contains("\"LeaseOwner\" = NULL", StringComparison.Ordinal);

    /// <summary>
    /// Cancels and joins the waiter, then disposes any lease it obtained and the background holder. Every step runs
    /// even if an earlier one fails. Failures, including a waiter that does not stop within <paramref name="join"/>,
    /// are thrown only when <paramref name="surfaceErrors"/> is set, so they never replace a test's own assertion.
    /// </summary>
    private static async Task CleanUpInteractiveWaitAsync(
        CancellationTokenSource waiterCancellation,
        Task<IPrinterFileLease?>? waiting,
        IPrinterFileLease background,
        TimeSpan join,
        bool surfaceErrors)
    {
        List<Exception> failures = [];
        try
        {
            await waiterCancellation.CancelAsync();
            if (waiting is not null && await waiting.WaitAsync(join) is { } late)
            {
                await late.DisposeAsync();
            }
        }
        catch (OperationCanceledException)
        {
            // The waiter stopped because it was cancelled.
        }
        catch (Exception ex)
        {
            failures.Add(ex);
        }

        try
        {
            await background.DisposeAsync();
        }
        catch (Exception ex)
        {
            failures.Add(ex);
        }

        if (surfaceErrors && failures.Count > 0)
        {
            throw new AggregateException("Interactive-wait cleanup failed.", failures);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanUpInteractiveWait_FaultedOrStuckWaiter_StillDisposesHolder(bool faulted)
    {
        await using var fixture = await Fixture.CreateAsync(2);

        foreach (bool surfaceErrors in new[] { false, true })
        {
            IPrinterFileLease? background = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
            Assert.NotNull(background);
            using var cancellation = new CancellationTokenSource();
            TimeSpan join = TimeSpan.FromMilliseconds(100);
            if (surfaceErrors)
            {
                AggregateException failure = await Assert.ThrowsAsync<AggregateException>(async () =>
                    await CleanUpInteractiveWaitAsync(
                        cancellation, BrokenWaiterAsync(faulted), background, join, surfaceErrors: true));
                Assert.IsType(faulted ? typeof(InvalidOperationException) : typeof(TimeoutException),
                    Assert.Single(failure.InnerExceptions));
            }
            else
            {
                await CleanUpInteractiveWaitAsync(
                    cancellation, BrokenWaiterAsync(faulted), background, join, surfaceErrors: false);
            }

            // The holder was released: the same printer's lease is free again.
            await using IPrinterFileLease? next = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
            Assert.NotNull(next);
        }
    }

    private static Task<IPrinterFileLease?> BrokenWaiterAsync(bool faulted) => faulted
        ? Task.FromException<IPrinterFileLease?>(new InvalidOperationException("waiter faulted"))
        : new TaskCompletionSource<IPrinterFileLease?>().Task;

    [Fact]
    public async Task AcquireInteractiveAsync_CapacityWaitIsBounded()
    {
        await using var fixture = await Fixture.CreateAsync(1);
        await using IPrinterFileLease? holder = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(holder);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await fixture.Coordinator.TryAcquireInteractiveAsync(fixture.Second, TimeSpan.FromMilliseconds(800)));
        Assert.InRange(stopwatch.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AcquireInteractiveAsync_DoesNotWaitOnNonCapacityRefusal()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            await db.Printers.Where(x => x.Id == fixture.First)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(await fixture.Coordinator.TryAcquireInteractiveAsync(fixture.First, TimeSpan.FromSeconds(30)));
        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AcquireAsync_DiscoveryDisableDoesNotDisableExplicitCopy()
    {
        await using var fixture = await Fixture.CreateAsync(2, enabled: false);
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(lease);
        Assert.True(await lease.IsCurrentAsync());
    }

    [Fact]
    public async Task FenceAsync_ConfigurationChangeRejectsLatePublication()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(lease);
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            Printer printer = await db.Printers.SingleAsync(x => x.Id == fixture.First);
            printer.ServerUrl = "http://changed.invalid";
            await db.SaveChangesAsync();
        }

        Assert.False(await lease.IsCurrentAsync());
        await using AppDbContext publication = fixture.Factory.CreateDbContext();
        await using var transaction = await publication.Database.BeginTransactionAsync();
        Assert.False(await lease.FencePublicationAsync(publication));
    }

    [Fact]
    public async Task ForceRefreshAsync_BypassesDisabledDiscoveryAndBackoffButSharesExclusiveSlots()
    {
        await using var fixture = await Fixture.CreateAsync(1, enabled: false);
        fixture.SetIdle(fixture.First);
        fixture.SetIdle(fixture.Second);
        await using (IPrinterFileLease? enrollment = await fixture.Coordinator.TryAcquireAsync(fixture.First, true))
        {
            Assert.NotNull(enrollment);
        }
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            await db.PrinterFileScanStates.ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Enabled, false)
                .SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddYears(1))
                .SetProperty(x => x.InteractiveRequestedAtUtc, DateTime.UtcNow)
                .SetProperty(x => x.ConsecutiveFailures, 5));
        }

        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First);
        Assert.NotNull(lease);
        Assert.True(await lease.IsCurrentAsync());
        Assert.Null(await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First));
        Assert.Null(await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.Second));
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.Second, true));
        await lease.DisposeAsync();
        await using IPrinterFileLease? next = await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.Second);
        Assert.NotNull(next);
    }

    [Theory]
    [InlineData("printing")]
    [InlineData("paused")]
    [InlineData("mystery")]
    public async Task ForceRefreshAsync_RejectsNonIdleAcquisitionAndPublication(string activity)
    {
        await using var fixture = await Fixture.CreateAsync(1, enabled: false);
        fixture.SetActivity(fixture.First, activity);
        Assert.Null(await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First));
        fixture.SetIdle(fixture.First);
        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First);
        Assert.NotNull(lease);
        fixture.SetActivity(fixture.First, activity);
        Assert.False(await lease.IsCurrentAsync());
        await using AppDbContext db = fixture.Factory.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        Assert.False(await lease.FencePublicationAsync(db));
    }

    [Fact]
    public async Task ForceRefreshAsync_IdleLossCancelsRenewableOwnership()
    {
        await using var fixture = await Fixture.CreateAsync(1);
        fixture.SetIdle(fixture.First);
        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First);
        Assert.NotNull(lease);
        TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lease.Token.Register(() => lost.TrySetResult());
        fixture.SetActivity(fixture.First, "printing");
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(lease.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task AcquireAsync_ExpiredOwnerCannotPublishOrReleaseReplacement()
    {
        await using var fixture = await Fixture.CreateAsync(1);
        IPrinterFileLease? old = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(old);
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            await db.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.LeaseExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
            await db.PrinterFileIoSlots.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.LeaseExpiresAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        await using IPrinterFileLease? replacement = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(replacement);
        Assert.True(replacement.Fence > old.Fence);
        Assert.False(await old.IsCurrentAsync());
        await old.DisposeAsync();
        Assert.True(await replacement.IsCurrentAsync());
    }

    [Fact]
    public async Task FenceAsync_PerPrinterDiscoveryDisablePreservesInteractiveAuthority()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, true);
        Assert.NotNull(lease);
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            await db.PrinterFileScanStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false));
        }

        await using AppDbContext publication = fixture.Factory.CreateDbContext();
        await using var transaction = await publication.Database.BeginTransactionAsync();
        Assert.True(await lease.FencePublicationAsync(publication));
        await transaction.CommitAsync();
    }

    [Fact]
    public async Task AcquireAsync_ActiveDispatchDefersIdleLeasesUntilTerminal()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await fixture.PrepareFutureScanAsync();
        fixture.SetIdle(fixture.Second);
        await using (AppDbContext due = fixture.Factory.CreateDbContext())
        {
            await due.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        Guid attemptId = await fixture.StartDispatchAsync(fixture.First);

        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        await using (AppDbContext deferred = fixture.Factory.CreateDbContext())
        {
            PrinterFileScanState state = await deferred.PrinterFileScanStates.AsNoTracking().SingleAsync();
            Assert.Equal(PrinterFileIndexPolicy.DispatchInFlightReasonCode, state.ReasonCode);
            Assert.Empty(await deferred.PrinterFileIoSlots.ToArrayAsync());
            await deferred.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        }

        Assert.Null(await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First));
        await using (IPrinterFileLease? other = await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.Second))
        {
            Assert.NotNull(other);
        }

        await using (IPrinterFileLease? interactive = await fixture.Coordinator.TryAcquireAsync(fixture.First, true))
        {
            Assert.NotNull(interactive);
        }

        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            await db.QueueDispatchAttempts.Where(x => x.Id == attemptId)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.TerminalAtUtc, DateTime.UtcNow));
            await db.PrinterFileScanStates.Where(x => x.SourcePrinterId == fixture.First).ExecuteUpdateAsync(s => s
                .SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddMinutes(-1))
                .SetProperty(x => x.InteractiveRequestedAtUtc, (DateTime?)null));
        }

        await using IPrinterFileLease? resumed = await fixture.Coordinator.TryAcquireAsync(fixture.First, false);
        Assert.NotNull(resumed);
    }

    [Fact]
    public async Task AcquireAsync_DispatchClaimCancelsHeldIdleLease()
    {
        await using var fixture = await Fixture.CreateAsync(1);
        fixture.SetIdle(fixture.First);
        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireForRefreshAsync(fixture.First);
        Assert.NotNull(lease);
        TaskCompletionSource lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration registration = lease.Token.Register(() => lost.TrySetResult());

        await fixture.StartDispatchAsync(fixture.First);

        Assert.False(await lease.IsCurrentAsync());
        await lost.Task.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(lease.Token.IsCancellationRequested);
    }

    [Fact]
    public async Task AcquireAsync_UnknownRawActivityNeverCountsAsIdle()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        fixture.Status.Setup(x => x.GetSnapshot(fixture.First)).Returns(new PrinterStatusCacheSnapshot(
            new PrinterStatusDto(fixture.First, true, "Idle") { RawActivityState = "mystery" }, DateTime.UtcNow));
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        await using AppDbContext db = fixture.Factory.CreateDbContext();
        await db.PrinterFileScanStates.ExecuteUpdateAsync(s =>
            s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddDays(-1)));
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        Assert.Empty(await db.PrinterFileIoSlots.ToArrayAsync());
    }

    [Fact]
    public async Task AcquireAsync_BusyDeferralMovesDueTimeWithoutRefreshingObservation()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await fixture.Coordinator.TryAcquireAsync(fixture.First, false);
        await using AppDbContext db = fixture.Factory.CreateDbContext();
        DateTime previousSeen = DateTime.UtcNow.AddHours(-1);
        await db.PrinterFileScanStates.ExecuteUpdateAsync(update => update
            .SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddMinutes(-1))
            .SetProperty(x => x.LastCompleteScanAtUtc, previousSeen));
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        PrinterFileScanState deferred = await db.PrinterFileScanStates.AsNoTracking().SingleAsync();
        Assert.True(deferred.NextScanAtUtc > DateTime.UtcNow);
        Assert.Equal("waiting_for_confirmed_idle", deferred.ReasonCode);
        Assert.Equal(previousSeen, deferred.LastCompleteScanAtUtc);
        Assert.Empty(await db.PrinterFileIoSlots.ToArrayAsync());
    }

    [Fact]
    public async Task FenceAsync_DisablingBackgroundIndexRejectsScanButKeepsOwnedBytes()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        fixture.Status.Setup(x => x.GetSnapshot(fixture.First)).Returns(new PrinterStatusCacheSnapshot(
            new PrinterStatusDto(fixture.First, true, "Idle") { RawActivityState = "ready" }, DateTime.UtcNow));
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            await db.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddDays(-1)));
        }

        await using IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, false);
        Assert.NotNull(lease);
        Assert.True(await lease.IsCurrentAsync());
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            AppSettingsEntity policy = await db.AppSettingsEntities.SingleAsync();
            policy.SettingsJson = JsonSerializer.Serialize(new PrinterFileIndexSettings { Enabled = false });
            await db.SaveChangesAsync();
        }

        await using AppDbContext publication = fixture.Factory.CreateDbContext();
        await using var transaction = await publication.Database.BeginTransactionAsync();
        Assert.False(await lease.FencePublicationAsync(publication));
    }

    [Fact]
    public async Task AcquireAsync_DueEnrichmentClaimsIdleBackgroundLeaseBeforeNextScan()
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await fixture.PrepareFutureScanAsync();
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));

        PrinterFileLocation location = await fixture.AddLocationAsync(fixture.First);
        await using (IPrinterFileLease? lease = await fixture.Coordinator.TryAcquireAsync(fixture.First, false))
        {
            Assert.NotNull(lease);
            Assert.True(await lease.IsCurrentAsync());
        }

        await using AppDbContext db = fixture.Factory.CreateDbContext();
        Assert.True((await db.PrinterFileScanStates.AsNoTracking().SingleAsync()).NextScanAtUtc > DateTime.UtcNow);
        db.PrinterFileEnrichments.Add(new PrinterFileEnrichment
        {
            LocationId = location.Id,
            SourceIdentity = PrinterFileEnrichmentIdentity.For(location),
            ExtractorVersion = PrinterFileEnrichmentLimits.ExtractorVersion,
            MetadataState = PrinterFileEnrichmentState.Ready,
            ThumbnailState = PrinterFileEnrichmentState.Absent,
            NextAttemptAtUtc = DateTime.UtcNow.AddHours(24),
        });
        await db.SaveChangesAsync();
        await fixture.PostponeScanAsync();
        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
    }

    [Theory]
    [InlineData("settings")]
    [InlineData("printer")]
    [InlineData("busy")]
    [InlineData("interactive")]
    [InlineData("generation")]
    public async Task AcquireAsync_DueEnrichmentNeverBypassesBackgroundEligibility(string blocker)
    {
        await using var fixture = await Fixture.CreateAsync(2);
        await fixture.PrepareFutureScanAsync();
        PrinterFileLocation location = await fixture.AddLocationAsync(fixture.First);
        await using (AppDbContext db = fixture.Factory.CreateDbContext())
        {
            switch (blocker)
            {
                case "settings":
                    AppSettingsEntity policy = await db.AppSettingsEntities.SingleAsync();
                    policy.SettingsJson = JsonSerializer.Serialize(new PrinterFileIndexSettings
                    {
                        Enabled = false,
                        MaxConcurrentIo = 2,
                    });
                    await db.SaveChangesAsync();
                    break;
                case "printer":
                    await db.PrinterFileScanStates.ExecuteUpdateAsync(s => s.SetProperty(x => x.Enabled, false));
                    break;
                case "busy":
                    fixture.SetActivity(fixture.First, "printing");
                    break;
                case "interactive":
                    await db.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                        s.SetProperty(x => x.InteractiveRequestedAtUtc, DateTime.UtcNow));
                    break;
                default:
                    await db.PrinterFileLocations.Where(x => x.Id == location.Id).ExecuteUpdateAsync(s =>
                        s.SetProperty(x => x.ConfigurationGeneration, x => x.ConfigurationGeneration + 1));
                    break;
            }
        }

        Assert.Null(await fixture.Coordinator.TryAcquireAsync(fixture.First, false));
        await using AppDbContext check = fixture.Factory.CreateDbContext();
        Assert.Empty(await check.PrinterFileIoSlots.ToArrayAsync());
        Assert.Null((await check.PrinterFileScanStates.AsNoTracking().SingleAsync()).LeaseOwner);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(30)]
    public void NextDelay_IncludesJitterInsideSixHourCap(int failures)
    {
        TimeSpan delay = PrinterFileIndexPolicy.NextDelay(
            Guid.NewGuid(), failures, new PrinterFileIndexSettings { ScanIntervalMinutes = 1440 });
        Assert.InRange(delay, TimeSpan.Zero, TimeSpan.FromHours(6));
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly SqliteConnection _keepAlive;
        private readonly DbContextOptions<AppDbContext> _options;

        private Fixture(
            SqliteConnection keepAlive,
            DbContextOptions<AppDbContext> options,
            IDbContextFactory<AppDbContext> factory,
            CommandFaultInterceptor commands)
        {
            _keepAlive = keepAlive;
            _options = options;
            Commands = commands;
            Factory = factory;
            Coordinator = new PrinterFileLeaseCoordinator(factory, Status.Object,
                NullLogger<PrinterFileLeaseCoordinator>.Instance);
        }

        public Guid First { get; } = Guid.NewGuid();

        public Guid Second { get; } = Guid.NewGuid();

        public IDbContextFactory<AppDbContext> Factory { get; }

        /// <summary>Fails selected non-query commands, such as a lease release, on every context.</summary>
        public CommandFaultInterceptor Commands { get; }

        public Mock<IPrinterStatusCacheReader> Status { get; } = new();

        public PrinterFileLeaseCoordinator Coordinator { get; }

        public List<FaultingDbContext> InjectSaveFailures(Func<int, Exception?> failure)
        {
            DbContextOptions<AppDbContext> options = _options;
            List<FaultingDbContext> attempts = [];
            Mock.Get(Factory).Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() =>
                {
                    int attempt = attempts.Count + 1;
                    var context = new FaultingDbContext(options, () => failure(attempt));
                    attempts.Add(context);
                    return context;
                });
            return attempts;
        }

        public void SetIdle(Guid printerId) => SetActivity(printerId, "ready");

        public void SetActivity(Guid printerId, string activity) =>
            Status.Setup(x => x.GetSnapshot(printerId)).Returns(new PrinterStatusCacheSnapshot(
                new PrinterStatusDto(printerId, true, activity) { RawActivityState = activity }, DateTime.UtcNow));

        /// <summary>Enrolls the first printer as idle with its next inventory scan an hour away.</summary>
        public async Task PrepareFutureScanAsync()
        {
            SetIdle(First);
            await using AppDbContext db = Factory.CreateDbContext();
            Printer printer = await db.Printers.AsNoTracking().SingleAsync(x => x.Id == First);
            db.PrinterFileScanStates.Add(new PrinterFileScanState
            {
                Id = First,
                SourcePrinterId = First,
                RegisteredPrinterId = First,
                ConfigurationFingerprint = PrinterFileIndexPolicy.ConfigurationFingerprint(printer),
                NextScanAtUtc = DateTime.UtcNow.AddHours(1),
            });
            await db.SaveChangesAsync();
        }

        public async Task<(long Revision, DateTime? InteractiveRequestedAtUtc)> ScanStateDemandAsync(Guid printerId)
        {
            await using AppDbContext db = Factory.CreateDbContext();
            PrinterFileScanState state = await db.PrinterFileScanStates.AsNoTracking()
                .SingleAsync(x => x.SourcePrinterId == printerId);
            return (state.Revision, state.InteractiveRequestedAtUtc);
        }

        public async Task PostponeScanAsync()
        {
            await using AppDbContext db = Factory.CreateDbContext();
            await db.PrinterFileScanStates.ExecuteUpdateAsync(s =>
                s.SetProperty(x => x.NextScanAtUtc, DateTime.UtcNow.AddHours(1)));
        }

        /// <summary>Claims the printer for a dispatch whose backend outcome is not yet terminal.</summary>
        public async Task<Guid> StartDispatchAsync(Guid printerId)
        {
            await using AppDbContext db = Factory.CreateDbContext();
            var attempt = new QueueDispatchAttempt
            {
                Id = Guid.NewGuid(),
                PrinterId = printerId,
                AttemptNumber = 1,
                ClaimedAtUtc = DateTime.UtcNow,
                Outcome = DispatchAttemptOutcome.InProgress,
                BackendCallPhase = DispatchBackendCallPhase.BackendCall,
                UpdatedAtUtc = DateTime.UtcNow,
            };
            db.QueueDispatchAttempts.Add(attempt);
            db.PrinterDispatchStates.Add(new PrinterDispatchState
            {
                PrinterId = printerId,
                ActiveDispatchAttemptId = attempt.Id,
            });
            await db.SaveChangesAsync();
            return attempt.Id;
        }

        public async Task<PrinterFileLocation> AddLocationAsync(Guid printerId)
        {
            await using AppDbContext db = Factory.CreateDbContext();
            PrinterFileScanState state = await db.PrinterFileScanStates.AsNoTracking()
                .SingleAsync(x => x.SourcePrinterId == printerId);
            PrinterFileLocation location = new()
            {
                Id = Guid.NewGuid(),
                SourcePrinterId = printerId,
                RegisteredPrinterId = printerId,
                StorageRoot = "gcodes",
                RelativePath = "part.gcode",
                IdentityKey = PrinterInventoryPath.ComputeIdentity("gcodes", "part.gcode"),
                DisplayName = "part.gcode",
                SizeBytes = 42,
                ConfigurationGeneration = state.ConfigurationGeneration,
                MutationGeneration = state.MutationGeneration,
                Availability = PrinterFileAvailability.Available,
            };
            db.PrinterFileLocations.Add(location);
            await db.SaveChangesAsync();
            return location;
        }

        public static async Task<Fixture> CreateAsync(int slots, bool enabled = true)
        {
            // Leases renew and waiters poll while the test reads, so each context gets its own connection, as in
            // production. A shared SqliteConnection is not thread-safe and collides mid-statement (#4411).
            var keepAlive = new SqliteConnection(
                $"Data Source=file:lease_{Guid.NewGuid():N}?mode=memory&cache=shared;Pooling=False");
            await keepAlive.OpenAsync();
            var commands = new CommandFaultInterceptor();
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(keepAlive.ConnectionString)
                .AddInterceptors(commands).Options;
            var factory = new Mock<IDbContextFactory<AppDbContext>>();
            factory.Setup(x => x.CreateDbContext()).Returns(() => new AppDbContext(options));
            factory.Setup(x => x.CreateDbContextAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new AppDbContext(options));
            var fixture = new Fixture(keepAlive, options, factory.Object, commands);
            await using AppDbContext db = factory.Object.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            var manufacturer = new Manufacturer { Id = Guid.NewGuid(), Name = "Lease test" };
            var model = new PrinterModel { Id = Guid.NewGuid(), Name = "Lease test", Manufacturer = manufacturer };
            db.Printers.AddRange(
                new Printer
                {
                    Id = fixture.First,
                    Name = "One",
                    ServerUrl = "http://one.invalid",
                    Manufacturer = manufacturer,
                    Model = model,
                    IsEnabled = true,
                },
                new Printer
                {
                    Id = fixture.Second,
                    Name = "Two",
                    ServerUrl = "http://two.invalid",
                    Manufacturer = manufacturer,
                    Model = model,
                    IsEnabled = true,
                });
            db.AppSettingsEntities.Add(new AppSettingsEntity
            {
                Key = PrinterFileIndexSettings.SectionName,
                SettingsJson = JsonSerializer.Serialize(new PrinterFileIndexSettings
                {
                    Enabled = enabled,
                    MaxConcurrentIo = slots,
                }),
            });
            await db.SaveChangesAsync();
            return fixture;
        }

        public ValueTask DisposeAsync() => _keepAlive.DisposeAsync();
    }

    private sealed class CommandFaultInterceptor : DbCommandInterceptor
    {
        private Func<DbCommand, Exception?>? _fault;

        /// <summary>Returns the exception to throw before a non-query command runs, or null to let it run.</summary>
        public Func<DbCommand, Exception?>? Fault
        {
            get => Volatile.Read(ref _fault);
            set => Volatile.Write(ref _fault, value);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default) =>
            Fault?.Invoke(command) is { } failure
                ? throw failure
                : base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }

    private sealed class FaultingDbContext(DbContextOptions<AppDbContext> options, Func<Exception?> failureAfterSave) : AppDbContext(options)
    {
        public bool Disposed { get; private set; }

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            int result = await base.SaveChangesAsync(cancellationToken);
            // Fail after writes so a retry must roll back both the state and slot before creating a fresh context.
            if (failureAfterSave() is { } failure)
            {
                throw failure;
            }

            return result;
        }

        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            Disposed = true;
        }
    }
}
