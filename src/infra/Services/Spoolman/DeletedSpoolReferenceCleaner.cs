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
    /// Clears the loaded-spool fields on every toolhead still bound to
    /// <paramref name="spoolId"/> in the central Spoolman namespace identified by
    /// <paramref name="centralBaseUrl"/>. Toolheads whose spool ID belongs to another
    /// namespace (a Moonraker printer's native Spoolman) or that were rebound to a
    /// different spool are left untouched.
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
        if (spoolId <= 0 || string.IsNullOrWhiteSpace(centralBaseUrl))
        {
            return 0;
        }

        CanonicalSpoolIdentity deletedIdentity;
        try
        {
            deletedIdentity = new CanonicalSpoolIdentity(SpoolSourceKind.Central, centralBaseUrl, spoolId);
        }
        catch (ArgumentException)
        {
            return 0;
        }

        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        List<Toolhead> candidates = await db.Toolheads
            .AsNoTracking()
            .Include(t => t.Printer)
            .Where(t => t.CurrentSpoolId == spoolId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        Toolhead[] matched = [.. candidates.Where(t =>
            t.Printer is not null &&
            CanonicalSpoolIdentity.FromPrinter(t.Printer, spoolId, centralBaseUrl) == deletedIdentity)];
        if (matched.Length == 0)
        {
            return 0;
        }

        Guid[] toolheadIds = [.. matched.Select(t => t.Id)];
        DateTime nowUtc = DateTime.UtcNow;

        // Re-check CurrentSpoolId in the UPDATE so a toolhead rebound to another spool
        // between the read and the write keeps its new binding.
        int cleared = await db.Toolheads
            .Where(t => toolheadIds.Contains(t.Id) && t.CurrentSpoolId == spoolId)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(t => t.CurrentSpoolId, (int?)null)
                    .SetProperty(t => t.CurrentMaterial, (string?)null)
                    .SetProperty(t => t.CurrentFilamentColor, (string?)null)
                    .SetProperty(t => t.UpdatedAt, nowUtc),
                ct)
            .ConfigureAwait(false);

        _logger.LogInformation(
            "Cleared deleted central Spoolman spool {SpoolId} from {Count} toolhead(s)",
            spoolId,
            cleared);

        if (cleared > 0 && coverageBroadcaster is not null)
        {
            foreach (Guid printerId in matched.Select(t => t.PrinterId).Distinct())
            {
                try
                {
                    await coverageBroadcaster.BroadcastPrinterChangedAsync(
                        printerId,
                        FilamentCoverageChangeReasons.SpoolBinding,
                        ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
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
