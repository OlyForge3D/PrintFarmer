using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.PrusaConnectLocal;

/// <summary>
/// Serializes Prusa Connect Local synchronization and ledger edits across API instances (issue #4265).
/// </summary>
public interface IPrusaConnectLocalSyncCoordinator
{
    /// <summary>Acquires the cluster-wide sync lease, waiting up to <paramref name="wait"/> while another holder has it.</summary>
    /// <param name="wait">How long to keep retrying; <see cref="TimeSpan.Zero"/> tries once.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lease, or null when it stayed held elsewhere. Dispose the lease to release it.</returns>
    Task<IPrusaConnectLocalSyncLease?> TryAcquireAsync(TimeSpan wait, CancellationToken ct);
}

/// <summary>A held sync lease. Every ledger or enrolment write must be fenced by it.</summary>
public interface IPrusaConnectLocalSyncLease : IAsyncDisposable
{
    /// <summary>The fencing token written to the lease row for this acquisition.</summary>
    Guid OwnerId { get; }

    /// <summary>True once the lease was observed to belong to someone else; no further writes are allowed.</summary>
    bool IsLost { get; }

    /// <summary>
    /// Confirms, inside the caller's open transaction, that this acquisition still owns the lease, and extends it.
    /// The lease row stays locked until the transaction ends, so no other instance can take over before commit.
    /// </summary>
    /// <param name="db">A context with an open transaction.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False when the lease was lost; the caller must roll back.</returns>
    /// <exception cref="InvalidOperationException">No transaction is open on a relational provider.</exception>
    Task<bool> FenceAsync(AppDbContext db, CancellationToken ct);

    /// <summary>Saves pending changes in a transaction fenced by this lease.</summary>
    /// <param name="db">The context to save.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>False, saving nothing, when the lease was lost.</returns>
    Task<bool> SaveChangesAsync(AppDbContext db, CancellationToken ct);
}

/// <summary>Raised when a ledger edit cannot obtain the sync lease in time.</summary>
public sealed class PrusaConnectLocalSyncBusyException : Exception
{
    public PrusaConnectLocalSyncBusyException()
        : base("Another Prusa Connect Local synchronization is in progress. Try again shortly.")
    {
    }

    public PrusaConnectLocalSyncBusyException(string message)
        : base(message)
    {
    }

    public PrusaConnectLocalSyncBusyException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>Raised inside a synchronization pass whose lease was taken over; the pass stops without writing.</summary>
public sealed class PrusaConnectLocalSyncLeaseLostException : Exception
{
    public PrusaConnectLocalSyncLeaseLostException()
        : base("The Prusa Connect Local sync lease was lost.")
    {
    }

    public PrusaConnectLocalSyncLeaseLostException(string message)
        : base(message)
    {
    }

    public PrusaConnectLocalSyncLeaseLostException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Database lease over the single <see cref="PrusaConnectLocalSyncLease"/> row.
/// </summary>
/// <remarks>
/// Acquisition is a conditional update that succeeds only while the row is free or expired, and stores a new
/// owner token. Writes are fenced on that token rather than on time, so mutual exclusion does not depend on
/// clocks: an instance whose lease was taken over fails its next fence and stops. Clock skew between instances
/// only affects when an abandoned lease may be taken over, and must stay well below the lease duration.
/// A holder renews the lease in the background; a crashed holder's lease expires after the lease duration.
/// </remarks>
public sealed class PrusaConnectLocalSyncCoordinator(
    IDbContextFactory<AppDbContext> dbFactory,
    ILogger<PrusaConnectLocalSyncCoordinator> logger,
    TimeProvider? timeProvider = null) : IPrusaConnectLocalSyncCoordinator
{
    /// <summary>How long a lease survives without renewal.</summary>
    internal static readonly TimeSpan DefaultLeaseDuration = TimeSpan.FromSeconds(60);

    private readonly IDbContextFactory<AppDbContext> _dbFactory = dbFactory;
    private readonly ILogger _logger = logger;
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    internal TimeSpan LeaseDuration { get; init; } = DefaultLeaseDuration;

    internal TimeSpan RetryDelay { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Bounds each claim attempt. A holder in an enrolment transaction keeps the lease row locked, and a claim
    /// that would wait for it longer than this is treated as "held" rather than blocking the caller.
    /// </summary>
    internal TimeSpan ClaimTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The longest one acquisition may keep the lease. A holder that is alive but stuck stops renewing and fails
    /// its next fence after this, so it cannot block other instances indefinitely.
    /// </summary>
    internal TimeSpan MaxHold { get; init; } = TimeSpan.FromMinutes(15);

    internal string OwnerName { get; init; } = $"{Environment.MachineName}/{Environment.ProcessId}";

    /// <inheritdoc />
    public async Task<IPrusaConnectLocalSyncLease?> TryAcquireAsync(TimeSpan wait, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(wait, TimeSpan.Zero);
        System.Diagnostics.Stopwatch elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            Guid owner = Guid.NewGuid();
            PrusaConnectLocalSyncLease? holder;
            try
            {
                holder = await TryClaimAsync(owner, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A lock timeout or transient database error means the lease could not be proven free.
                _logger.LogWarning(ex, "Claiming the Prusa Connect Local sync lease failed; treating it as held");
                holder = new PrusaConnectLocalSyncLease { Id = PrusaConnectLocalSyncLease.SingletonId };
            }

            if (holder is null)
            {
                return new Lease(this, owner);
            }

            if (elapsed.Elapsed >= wait)
            {
                _logger.LogInformation(
                    "Prusa Connect Local sync lease is held by {Holder} until {ExpiresAtUtc:O}; not acquired after {Waited}",
                    holder.OwnerName,
                    holder.ExpiresAtUtc,
                    elapsed.Elapsed);
                return null;
            }

            TimeSpan remaining = wait - elapsed.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                continue;
            }

            TimeSpan delay = RetryDelay + TimeSpan.FromMilliseconds(System.Security.Cryptography.RandomNumberGenerator.GetInt32(0, 100));
            await Task.Delay(delay < remaining ? delay : remaining, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Claims the lease row when it is free or expired.</summary>
    /// <returns>Null when claimed; otherwise the current holder.</returns>
    private async Task<PrusaConnectLocalSyncLease?> TryClaimAsync(Guid owner, CancellationToken ct)
    {
        await using AppDbContext db = await _dbFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        if (db.Database.IsRelational())
        {
            db.Database.SetCommandTimeout(ClaimTimeout);
        }

        PrusaConnectLocalSyncLease? current = await db.PrusaConnectLocalSyncLeases
            .AsNoTracking()
            .SingleOrDefaultAsync(l => l.Id == PrusaConnectLocalSyncLease.SingletonId, ct)
            .ConfigureAwait(false);
        if (current is null)
        {
            await EnsureRowAsync(db, ct).ConfigureAwait(false);
        }

        DateTime now = _time.GetUtcNow().UtcDateTime;
        DateTime expires = now + LeaseDuration;
        string name = OwnerName;
        int claimed = await db.PrusaConnectLocalSyncLeases
            .Where(l => l.Id == PrusaConnectLocalSyncLease.SingletonId &&
                (l.OwnerId == null || l.ExpiresAtUtc == null || l.ExpiresAtUtc <= now))
            .ExecuteUpdateAsync(
                s => s.SetProperty(l => l.OwnerId, owner)
                    .SetProperty(l => l.OwnerName, name)
                    .SetProperty(l => l.AcquiredAtUtc, now)
                    .SetProperty(l => l.ExpiresAtUtc, expires),
                ct)
            .ConfigureAwait(false);
        if (claimed == 1)
        {
            if (current?.OwnerId is not null)
            {
                _logger.LogWarning(
                    "Took over the Prusa Connect Local sync lease held by {Holder}, which expired at {ExpiresAtUtc:O}",
                    current.OwnerName,
                    current.ExpiresAtUtc);
            }

            return null;
        }

        return current ?? new PrusaConnectLocalSyncLease { Id = PrusaConnectLocalSyncLease.SingletonId };
    }

    private async Task EnsureRowAsync(AppDbContext db, CancellationToken ct)
    {
        // The row is seeded by migrations; recreate it if something removed it.
        _ = db.PrusaConnectLocalSyncLeases.Add(new PrusaConnectLocalSyncLease { Id = PrusaConnectLocalSyncLease.SingletonId });
        try
        {
            _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            _logger.LogDebug(ex, "Prusa Connect Local sync lease row was created concurrently");
        }

        db.ChangeTracker.Clear();
    }

    private async Task<bool> ExtendAsync(AppDbContext db, Guid owner, CancellationToken ct)
    {
        DateTime expires = _time.GetUtcNow().UtcDateTime + LeaseDuration;
        int extended = await db.PrusaConnectLocalSyncLeases
            .Where(l => l.Id == PrusaConnectLocalSyncLease.SingletonId && l.OwnerId == owner)
            .ExecuteUpdateAsync(s => s.SetProperty(l => l.ExpiresAtUtc, expires), ct)
            .ConfigureAwait(false);
        return extended == 1;
    }

    private sealed class Lease : IPrusaConnectLocalSyncLease
    {
        private readonly PrusaConnectLocalSyncCoordinator _owner;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _renewal;
        private readonly System.Diagnostics.Stopwatch _held = System.Diagnostics.Stopwatch.StartNew();
        private int _lost;
        private int _disposed;

        public Lease(PrusaConnectLocalSyncCoordinator owner, Guid ownerId)
        {
            _owner = owner;
            OwnerId = ownerId;
            _renewal = RenewAsync();
        }

        public Guid OwnerId { get; }

        public bool IsLost => Volatile.Read(ref _lost) == 1;

        public async Task<bool> FenceAsync(AppDbContext db, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(db);
            if (IsLost)
            {
                return false;
            }

            if (_held.Elapsed > _owner.MaxHold)
            {
                MarkLost();
                return false;
            }

            if (db.Database.IsRelational() && db.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException("Fenced Prusa Connect Local writes require an open transaction.");
            }

            if (await _owner.ExtendAsync(db, OwnerId, ct).ConfigureAwait(false))
            {
                return true;
            }

            MarkLost();
            return false;
        }

        public async Task<bool> SaveChangesAsync(AppDbContext db, CancellationToken ct)
        {
            ArgumentNullException.ThrowIfNull(db);
            if (!db.ChangeTracker.HasChanges())
            {
                return !IsLost;
            }

            await using IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            if (!await FenceAsync(db, ct).ConfigureAwait(false))
            {
                return false;
            }

            _ = await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return true;
        }

        private void MarkLost()
        {
            if (Interlocked.Exchange(ref _lost, 1) == 0)
            {
                _owner._logger.LogWarning("Prusa Connect Local sync lease {OwnerId} is no longer held; further writes under it are refused", OwnerId);
            }
        }

        private async Task RenewAsync()
        {
            CancellationToken token = _stop.Token;
            try
            {
                using PeriodicTimer timer = new(_owner.LeaseDuration / 3, _owner._time);
                while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                {
                    if (_held.Elapsed > _owner.MaxHold)
                    {
                        // Let the lease expire so a stuck holder cannot block other instances forever.
                        _owner._logger.LogWarning(
                            "Prusa Connect Local sync lease {OwnerId} was held for more than {MaxHold}; no longer renewing it",
                            OwnerId,
                            _owner.MaxHold);
                        MarkLost();
                        return;
                    }

                    try
                    {
                        await using AppDbContext db = await _owner._dbFactory.CreateDbContextAsync(token).ConfigureAwait(false);
                        if (!await _owner.ExtendAsync(db, OwnerId, token).ConfigureAwait(false))
                        {
                            MarkLost();
                            return;
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                    {
                        // A transient failure is retried; the next fence detects a takeover.
                        _owner._logger.LogWarning(ex, "Renewing the Prusa Connect Local sync lease {OwnerId} failed", OwnerId);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _owner._logger.LogDebug("Prusa Connect Local sync lease {OwnerId} renewal stopped", OwnerId);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            using CancellationTokenSource stop = _stop;
            await stop.CancelAsync().ConfigureAwait(false);
#pragma warning disable VSTHRD003 // The owned renewal task has no synchronization-context dependency.
            try
            {
                await _renewal.ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                _owner._logger.LogWarning(ex, "Prusa Connect Local sync lease renewal was cancelled unexpectedly");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _owner._logger.LogWarning(ex, "Prusa Connect Local sync lease renewal stopped unexpectedly");
            }
#pragma warning restore VSTHRD003

            try
            {
                await using AppDbContext db = await _owner._dbFactory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                _ = await db.PrusaConnectLocalSyncLeases
                    .Where(l => l.Id == PrusaConnectLocalSyncLease.SingletonId && l.OwnerId == OwnerId)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(l => l.OwnerId, (Guid?)null)
                            .SetProperty(l => l.OwnerName, (string?)null)
                            .SetProperty(l => l.AcquiredAtUtc, (DateTime?)null)
                            .SetProperty(l => l.ExpiresAtUtc, (DateTime?)null),
                        CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException ex)
            {
                _owner._logger.LogWarning(ex, "Releasing the Prusa Connect Local sync lease was cancelled; it expires on its own");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _owner._logger.LogWarning(ex, "Releasing the Prusa Connect Local sync lease failed; it expires on its own");
            }
        }
    }
}
