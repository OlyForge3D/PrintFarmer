using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.PartsInventory;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Farm.Infrastructure.Services.Gcode.PrinterFiles;

/// <summary>Database-fenced, renewable feature ownership across API replicas.</summary>
public sealed class PrinterFileLeaseCoordinator(
    IDbContextFactory<AppDbContext> dbFactory,
    IPrinterStatusCacheReader statusCache,
    ILogger<PrinterFileLeaseCoordinator> logger) : IPrinterFileLeaseCoordinator
{
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(45);
    internal const int AcquisitionAttempts = 8;
    internal const int ReleaseAttempts = 4;

    // A waiting request refreshes its interactive demand only this often. Rewriting the scan state on every poll
    // would advance the revision the current holder's renewal fence compares against and cancel its lease.
    private static readonly TimeSpan InteractiveDemandRefresh = TimeSpan.FromSeconds(30);

    public Task<IPrinterFileLease?> TryAcquireAsync(
        Guid printerId, bool interactive, CancellationToken ct = default) =>
        TryAcquireLeaseAsync(printerId, interactive, requireIdle: !interactive, ct);

    public Task<IPrinterFileLease?> TryAcquireForRefreshAsync(Guid printerId, CancellationToken ct = default) =>
        TryAcquireLeaseAsync(printerId, interactive: true, requireIdle: true, ct);

    public async Task<IPrinterFileLease?> TryAcquireInteractiveAsync(
        Guid printerId, TimeSpan capacityWait, CancellationToken ct = default)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        int attempt = 0;
        while (true)
        {
            attempt++;
            (IPrinterFileLease? lease, bool capacityBusy) = await TryAcquireCoreAsync(
                printerId, interactive: true, requireIdle: false, refreshDemandOnly: attempt > 1, ct);
            TimeSpan delay = TimeSpan.FromMilliseconds(RandomNumberGenerator.GetInt32(200, 350));
            if (lease is not null || !capacityBusy || elapsed.Elapsed + delay >= capacityWait)
            {
                if (lease is null || attempt > 1)
                {
                    logger.LogInformation(
                        "Interactive printer-file lease for {PrinterId} {Outcome} after {Attempts} attempt(s) in {ElapsedMs}ms (capacityBusy={CapacityBusy})",
                        printerId,
                        lease is null ? "refused" : "acquired",
                        attempt,
                        (long)elapsed.Elapsed.TotalMilliseconds,
                        capacityBusy);
                }

                return lease;
            }

            await Task.Delay(delay, ct);
        }
    }

    private async Task<IPrinterFileLease?> TryAcquireLeaseAsync(
        Guid printerId, bool interactive, bool requireIdle, CancellationToken ct) =>
        (await TryAcquireCoreAsync(printerId, interactive, requireIdle, refreshDemandOnly: false, ct)).Lease;

    private async Task<(IPrinterFileLease? Lease, bool CapacityBusy)> TryAcquireCoreAsync(
        Guid printerId, bool interactive, bool requireIdle, bool refreshDemandOnly, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= AcquisitionAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return await TryAcquireOnceAsync(printerId, interactive, requireIdle, refreshDemandOnly, ct);
            }
            catch (Exception ex) when (IsAcquisitionConflict(ex))
            {
                logger.LogDebug(ex, "Printer file lease acquisition raced for {PrinterId}; attempt {Attempt}", printerId, attempt);
            }

            if (attempt < AcquisitionAttempts)
            {
                // The aborted transaction and tracker are disposed before retrying the entire allocation.
                int backoffMs = Math.Min(25 << (attempt - 1), 250) + RandomNumberGenerator.GetInt32(25, 100);
                await Task.Delay(TimeSpan.FromMilliseconds(backoffMs), ct);
            }
        }

        logger.LogWarning(
            "Printer file lease acquisition remained contended for {PrinterId} after {Attempts} attempts; deferring",
            printerId, AcquisitionAttempts);
        return (null, true);
    }

    private static bool IsAcquisitionConflict(Exception exception)
    {
        // Npgsql's non-retrying execution strategy wraps serialization failures in InvalidOperationException.
        if (exception is InvalidOperationException { InnerException: { } inner })
        {
            exception = inner;
        }

        if (exception is DbUpdateConcurrencyException)
        {
            return true;
        }

        if (exception is DbUpdateException update)
        {
            if (PartInventoryService.IsUniqueViolation(update))
            {
                return true;
            }

            exception = update.InnerException ?? update;
        }

        return exception switch
        {
            PostgresException postgres => postgres.SqlState is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.DeadlockDetected,
            SqlException sqlServer => sqlServer.Number is 1205 or 3960 or 1222,
            SqliteException sqlite => sqlite.SqliteErrorCode is 5 or 6,
            _ => false,
        };
    }

    private async Task<(IPrinterFileLease? Lease, bool CapacityBusy)> TryAcquireOnceAsync(
        Guid printerId, bool interactive, bool requireIdle, bool refreshDemandOnly, CancellationToken ct)
    {
        await using AppDbContext db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        DateTime now = DateTime.UtcNow;
        var settings = await PrinterFileIndexPolicy.ReadAsync(db, ct);
        Printer? printer = await db.Printers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == printerId, ct);
        if (printer is null || !printer.IsEnabled)
        {
            return (null, false);
        }

        if (!await db.AppSettingsEntities.AnyAsync(x => x.Key == PrinterFileIndexSettings.SectionName, ct))
        {
            db.AppSettingsEntities.Add(new AppSettingsEntity
            {
                Key = PrinterFileIndexSettings.SectionName,
                SettingsJson = JsonSerializer.Serialize(settings),
                UpdatedAt = now,
            });
        }

        string fingerprint = PrinterFileIndexPolicy.ConfigurationFingerprint(printer);
        PrinterFileScanState? state = await db.PrinterFileScanStates
            .SingleOrDefaultAsync(x => x.SourcePrinterId == printerId, ct);
        if (state is null)
        {
            state = new PrinterFileScanState
            {
                Id = printerId,
                SourcePrinterId = printerId,
                RegisteredPrinterId = printerId,
                ConfigurationFingerprint = fingerprint,
                NextScanAtUtc = now + PrinterFileIndexPolicy.InitialJitter(printerId, settings),
            };
            db.PrinterFileScanStates.Add(state);
        }

        if (state.ConfigurationFingerprint != fingerprint)
        {
            state.ConfigurationFingerprint = fingerprint;
            state.ConfigurationGeneration++;
            state.ConsecutiveFailures = 0;
            state.Outcome = PrinterFileScanOutcome.NeverScanned;
            state.NextScanAtUtc = now;
        }

        if (interactive && (!refreshDemandOnly || state.InteractiveRequestedAtUtc is not { } requested ||
            requested <= now - InteractiveDemandRefresh))
        {
            state.InteractiveRequestedAtUtc = now;
        }

        bool occupied = state.LeaseOwner.HasValue && state.LeaseExpiresAtUtc > now;
        bool idleTelemetry = !requireIdle || PrinterFileIndexPolicy.IsConfirmedIdle(statusCache.GetSnapshot(printerId), now);
        bool dispatchInFlight = requireIdle && idleTelemetry &&
            await PrinterFileIndexPolicy.HasDispatchInFlightAsync(db, printerId, ct);
        bool confirmedIdle = idleTelemetry && !dispatchInFlight;

        // Due per-file enrichment may claim an idle background lease before the next inventory scan.
        bool scheduled = state.NextScanAtUtc <= now ||
            (!interactive && settings.Enabled && state.Enabled && confirmedIdle && !occupied &&
             await PrinterFileEnrichmentSchedule.AnyDueAsync(
                 db, printerId, state.ConfigurationGeneration, state.MutationGeneration, now, ct));
        bool deferred = !interactive && (!settings.Enabled || !state.Enabled ||
            !scheduled ||
            state.InteractiveRequestedAtUtc > now.AddMinutes(-2) ||
            !confirmedIdle);
        if (occupied || deferred || !confirmedIdle)
        {
            if (!occupied && !interactive && settings.Enabled && state.Enabled &&
                state.NextScanAtUtc <= now && !confirmedIdle)
            {
                state.NextScanAtUtc = now + TimeSpan.FromSeconds(30) +
                    PrinterFileIndexPolicy.InitialJitter(printerId, settings);
                state.ReasonCode = dispatchInFlight
                    ? PrinterFileIndexPolicy.DispatchInFlightReasonCode
                    : "waiting_for_confirmed_idle";
            }

            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (null, occupied && !deferred && confirmedIdle);
        }

        List<PrinterFileIoSlot> slots = await db.PrinterFileIoSlots.OrderBy(x => x.Id).ToListAsync(ct);
        PrinterFileIoSlot? slot = null;
        int occupiedSlots = slots.Count(x => x.LeaseOwner.HasValue && x.LeaseExpiresAtUtc > now);
        int start = RandomNumberGenerator.GetInt32(settings.MaxConcurrentIo);
        for (int index = 0; occupiedSlots < settings.MaxConcurrentIo && index < settings.MaxConcurrentIo; index++)
        {
            int number = ((start + index) % settings.MaxConcurrentIo) + 1;
            PrinterFileIoSlot? candidate = slots.SingleOrDefault(x => x.Id == number);
            if (candidate is null)
            {
                candidate = new PrinterFileIoSlot { Id = number };
                db.PrinterFileIoSlots.Add(candidate);
            }

            if (!candidate.LeaseOwner.HasValue || candidate.LeaseExpiresAtUtc <= now)
            {
                slot = candidate;
                break;
            }
        }

        if (slot is null)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return (null, true);
        }

        Guid owner = Guid.NewGuid();
        state.LeaseOwner = owner;
        state.LeaseExpiresAtUtc = now + LeaseDuration;
        state.LeaseFence++;
        state.InteractiveRequestedAtUtc = null;
        slot.LeaseOwner = owner;
        slot.SourcePrinterId = printerId;
        slot.LeaseExpiresAtUtc = state.LeaseExpiresAtUtc;
        slot.LeaseFence++;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return (new Lease(dbFactory, statusCache, logger, state, slot, fingerprint, interactive, requireIdle, ct), false);
    }

    private sealed class Lease : IPrinterFileLease
    {
        private readonly IDbContextFactory<AppDbContext> _dbFactory;
        private readonly ILogger _logger;
        private readonly IPrinterStatusCacheReader _statusCache;
        private readonly CancellationTokenSource _lifetime;
        private readonly Task _renewal;
        private readonly int _slotId;
        private readonly long _slotFence;
        private readonly string _fingerprint;
        private readonly bool _interactive;
        private readonly bool _requireIdle;
        private int _disposed;

        public Lease(
            IDbContextFactory<AppDbContext> dbFactory,
            IPrinterStatusCacheReader statusCache,
            ILogger logger,
            PrinterFileScanState state,
            PrinterFileIoSlot slot,
            string fingerprint,
            bool interactive,
            bool requireIdle,
            CancellationToken ct)
        {
            _dbFactory = dbFactory;
            _statusCache = statusCache;
            _logger = logger;
            _slotId = slot.Id;
            _slotFence = slot.LeaseFence;
            _fingerprint = fingerprint;
            _interactive = interactive;
            _requireIdle = requireIdle;
            PrinterId = state.SourcePrinterId;
            OwnerId = state.LeaseOwner!.Value;
            Fence = state.LeaseFence;
            ConfigurationGeneration = state.ConfigurationGeneration;
            MutationGeneration = state.MutationGeneration;
            _lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _renewal = RenewAsync();
        }

        public Guid PrinterId { get; }

        public Guid OwnerId { get; }

        public long Fence { get; }

        public long ConfigurationGeneration { get; }

        public long MutationGeneration { get; }

        public CancellationToken Token => _lifetime.Token;

        public async Task<bool> IsCurrentAsync(CancellationToken ct = default)
        {
            if (Token.IsCancellationRequested)
            {
                return false;
            }

            await using AppDbContext db = await _dbFactory.CreateDbContextAsync(ct);
            return await ReadCurrentAsync(db, ct) is not null;
        }

        public async Task<bool> FencePublicationAsync(AppDbContext db, CancellationToken ct = default)
        {
            if (db.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException("Printer file publication requires an explicit transaction.");
            }

            AppSettingsEntity? policy = await db.AppSettingsEntities.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Key == PrinterFileIndexSettings.SectionName, ct);
            if (policy is null)
            {
                return false;
            }

            var current = await ReadCurrentAsync(db, ct);
            if (Token.IsCancellationRequested || current is null)
            {
                return false;
            }

            (Printer printer, PrinterFileScanState state, PrinterFileIoSlot slot) = current.Value;
            int policyWrites = await db.AppSettingsEntities.Where(x => x.Id == policy.Id && x.Revision == policy.Revision)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision), ct);

            // Write all policy/ownership barriers in the caller's publication transaction.
            int printerWrites = await db.Printers.Where(x => x.Id == PrinterId && x.Revision == printer.Revision)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision), ct);
            int stateWrites = await db.PrinterFileScanStates.Where(x => x.Id == state.Id &&
                x.Revision == state.Revision && x.LeaseOwner == OwnerId && x.LeaseFence == Fence)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision + 1), ct);
            int slotWrites = await db.PrinterFileIoSlots.Where(x => x.Id == _slotId &&
                x.Revision == slot.Revision && x.LeaseOwner == OwnerId && x.LeaseFence == _slotFence)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Revision, x => x.Revision + 1), ct);
            return policyWrites == 1 && printerWrites == 1 && stateWrites == 1 && slotWrites == 1;
        }

        private async Task<(Printer Printer, PrinterFileScanState State, PrinterFileIoSlot Slot)?> ReadCurrentAsync(
            AppDbContext db, CancellationToken ct)
        {
            DateTime now = DateTime.UtcNow;
            var settings = await PrinterFileIndexPolicy.ReadAsync(db, ct);
            Printer? printer = await db.Printers.AsNoTracking().SingleOrDefaultAsync(x => x.Id == PrinterId, ct);
            PrinterFileScanState? state = await db.PrinterFileScanStates.AsNoTracking()
                .SingleOrDefaultAsync(x => x.SourcePrinterId == PrinterId, ct);
            PrinterFileIoSlot? slot = await db.PrinterFileIoSlots.AsNoTracking()
                .SingleOrDefaultAsync(x => x.Id == _slotId, ct);
            if (printer is null || !printer.IsEnabled ||
                PrinterFileIndexPolicy.ConfigurationFingerprint(printer) != _fingerprint ||
                state is null || state.RegisteredPrinterId != PrinterId ||
                state.ConfigurationGeneration != ConfigurationGeneration ||
                state.MutationGeneration != MutationGeneration ||
                state.LeaseOwner != OwnerId || state.LeaseFence != Fence ||
                !state.LeaseExpiresAtUtc.HasValue || state.LeaseExpiresAtUtc <= now ||
                slot is null || slot.LeaseOwner != OwnerId || slot.LeaseFence != _slotFence ||
                !slot.LeaseExpiresAtUtc.HasValue || slot.LeaseExpiresAtUtc <= now ||
                (!_interactive && (!settings.Enabled || !state.Enabled)) ||
                (_requireIdle && !PrinterFileIndexPolicy.IsConfirmedIdle(_statusCache.GetSnapshot(PrinterId), now)))
            {
                return null;
            }

            // Renewal re-runs this check, so a held idle lease is cancelled once a dispatch claims the printer.
            if (_requireIdle && await PrinterFileIndexPolicy.HasDispatchInFlightAsync(db, PrinterId, ct))
            {
                return null;
            }

            return (printer, state, slot);
        }

        private async Task RenewAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
                while (await timer.WaitForNextTickAsync(Token))
                {
                    await using AppDbContext db = await _dbFactory.CreateDbContextAsync(Token);
                    await using var transaction = await db.Database.BeginTransactionAsync(Token);
                    if (!await FencePublicationAsync(db, Token))
                    {
                        await _lifetime.CancelAsync();
                        return;
                    }

                    DateTime expires = DateTime.UtcNow + LeaseDuration;
                    await db.PrinterFileScanStates.Where(x => x.SourcePrinterId == PrinterId &&
                        x.LeaseOwner == OwnerId && x.LeaseFence == Fence)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseExpiresAtUtc, expires), Token);
                    await db.PrinterFileIoSlots.Where(x => x.Id == _slotId &&
                        x.LeaseOwner == OwnerId && x.LeaseFence == _slotFence)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseExpiresAtUtc, expires), Token);
                    await transaction.CommitAsync(Token);
                }
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Printer file lease renewal failed for {PrinterId}", PrinterId);
                await _lifetime.CancelAsync();
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            await _lifetime.CancelAsync();
#pragma warning disable VSTHRD003 // This owned background task has no foreground or synchronization-context dependency.
            try
            {
                await _renewal;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Printer file lease renewal stopped unexpectedly for {PrinterId}", PrinterId);
            }
#pragma warning restore VSTHRD003
            try
            {
                await ReleaseAsync();
            }
            finally
            {
                _lifetime.Dispose();
            }
        }

        // A transient conflict must not strand ownership until expiry, which would stall interactive waiters for up
        // to the lease duration. Each attempt uses a fresh context and only clears rows this owner and fence still
        // hold, so a retry after an ambiguous commit cannot release a successor's lease.
        private async Task ReleaseAsync()
        {
            for (int attempt = 1; attempt <= ReleaseAttempts; attempt++)
            {
                try
                {
                    await using AppDbContext db = await _dbFactory.CreateDbContextAsync();
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    await db.PrinterFileScanStates.Where(x => x.SourcePrinterId == PrinterId &&
                        x.LeaseOwner == OwnerId && x.LeaseFence == Fence)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseOwner, (Guid?)null)
                            .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                            .SetProperty(x => x.Revision, x => x.Revision + 1));
                    await db.PrinterFileIoSlots.Where(x => x.Id == _slotId &&
                        x.LeaseOwner == OwnerId && x.LeaseFence == _slotFence)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseOwner, (Guid?)null)
                            .SetProperty(x => x.LeaseExpiresAtUtc, (DateTime?)null)
                            .SetProperty(x => x.Revision, x => x.Revision + 1));
                    await transaction.CommitAsync();
                    return;
                }
                catch (Exception ex) when (attempt < ReleaseAttempts && IsAcquisitionConflict(ex))
                {
                    _logger.LogDebug(ex, "Printer file lease release raced for {PrinterId}; attempt {Attempt}", PrinterId, attempt);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(
                        ex,
                        "Printer file lease release failed for {PrinterId} after {Attempts} attempt(s); expiry will release ownership",
                        PrinterId,
                        attempt);
                    return;
                }

                int backoffMs = Math.Min(25 << (attempt - 1), 250) + RandomNumberGenerator.GetInt32(25, 100);
                await Task.Delay(TimeSpan.FromMilliseconds(backoffMs));
            }
        }
    }
}
