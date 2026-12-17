using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Settings;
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
        string deletedSource = CanonicalSpoolIdentity.NormalizeSourceIdentity(centralBaseUrl);
        await using AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        SettingsSectionSnapshot settings = scope.ServiceProvider.GetRequiredService<ISettingsService>()
            .GetSectionSnapshot(SpoolmanSettings.SectionName);
        if (settings.Value is not SpoolmanSettings current ||
            string.IsNullOrWhiteSpace(current.BaseUrl) ||
            CanonicalSpoolIdentity.NormalizeSourceIdentity(current.BaseUrl) != deletedSource)
        {
            _logger.LogWarning("Skipping cleanup for deleted spool {SpoolId} because the central Spoolman source changed", spoolId);
            return 0;
        }

        // Check the settings revision, backend and binding in the UPDATE itself.
        IQueryable<AppSettingsEntity> centralSettings = db.AppSettingsEntities
            .Where(s => s.Key == SpoolmanSettings.SectionName);
        IQueryable<Toolhead> matching = db.Toolheads.Where(t =>
            t.CurrentSpoolId == spoolId &&
            t.Printer != null && t.Printer.Backend != (int)PrinterBackend.Moonraker);
        if (settings.RowVersion == SettingsSectionSnapshot.AbsentRowVersion)
        {
            matching = matching.Where(_ => !centralSettings.Any());
        }
        else
        {
            long revision = RevisionETag.Decode(Convert.FromBase64String(settings.RowVersion));
            matching = matching.Where(_ => centralSettings.Any(s => s.Revision == revision));
        }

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
