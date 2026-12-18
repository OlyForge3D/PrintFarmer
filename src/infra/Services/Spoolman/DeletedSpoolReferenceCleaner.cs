using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Spoolman;

/// <summary>
/// Releases local toolhead bindings that reference a spool the central Spoolman server
/// has confirmed deleted (issue #3952).
/// </summary>
public interface IDeletedSpoolReferenceCleaner
{
    /// <summary>
    /// Clears the loaded-spool fields on every toolhead whose binding is stamped with
    /// <paramref name="spoolId"/> from the central Spoolman source identified by
    /// <paramref name="centralBaseUrl"/>. Bindings from another source, native/Moonraker
    /// bindings and legacy bindings with no recorded source are left untouched.
    /// </summary>
    /// <returns>The number of toolheads cleared.</returns>
    Task<int> ClearDeletedCentralSpoolAsync(string centralBaseUrl, int spoolId, CancellationToken ct);
}

/// <summary>
/// Default <see cref="IDeletedSpoolReferenceCleaner"/> that uses its own database scope so it
/// can be invoked from the transient Spoolman typed client without sharing the caller's
/// change tracker.
/// </summary>
public sealed class DeletedSpoolReferenceCleaner(
    IServiceScopeFactory scopeFactory,
    ILogger<DeletedSpoolReferenceCleaner> logger,
    IFilamentCoverageBroadcaster? coverageBroadcaster = null) : IDeletedSpoolReferenceCleaner
{
    private readonly IServiceScopeFactory _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
    private readonly ILogger<DeletedSpoolReferenceCleaner> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

    /// <inheritdoc/>
    public async Task<int> ClearDeletedCentralSpoolAsync(string centralBaseUrl, int spoolId, CancellationToken ct)
    {
        string? deletedSource = SpoolBindingMutationGate.NormalizeSource(centralBaseUrl);
        if (deletedSource is null)
        {
            return 0;
        }

        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Provenance, not the current settings, decides what is cleared: only bindings stamped
        // with the deleting server's source match, so a replacement binding to the same numeric
        // ID on another server (or a native/legacy binding) is never cleared, whichever order
        // the cleanup and the replacement bind commit in.
        IQueryable<Toolhead> matching = db.Toolheads.Where(t =>
            t.CurrentSpoolId == spoolId && t.CurrentSpoolSource == deletedSource);
        List<Guid> printerIds = await matching.Select(t => t.PrinterId).Distinct().ToListAsync(ct).ConfigureAwait(false);
        DateTime nowUtc = DateTime.UtcNow;
        int cleared = 0;
        foreach (Guid printerId in printerIds)
        {
            int printerCleared = await matching
                .Where(t => t.PrinterId == printerId)
                .ExecuteUpdateAsync(
                    setters => setters
                        .SetProperty(t => t.CurrentSpoolId, (int?)null)
                        .SetProperty(t => t.CurrentSpoolSource, (string?)null)
                        .SetProperty(t => t.CurrentMaterial, (string?)null)
                        .SetProperty(t => t.CurrentFilamentColor, (string?)null)
                        .SetProperty(t => t.UpdatedAt, nowUtc),
                    ct)
                .ConfigureAwait(false);
            cleared += printerCleared;
            if (printerCleared > 0 && coverageBroadcaster is not null)
            {
                try
                {
                    await coverageBroadcaster.BroadcastPrinterChangedAsync(
                        printerId,
                        FilamentCoverageChangeReasons.SpoolBinding,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogWarning(
                        ex,
                        "Failed to broadcast coverage change for printer {PrinterId} after clearing deleted spool {SpoolId}",
                        printerId,
                        spoolId);
                }
            }
        }

        return cleared;
    }
}
