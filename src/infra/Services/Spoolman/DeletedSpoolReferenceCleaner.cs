using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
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
    IConfiguration configuration,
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
        IQueryable<AppSettingsEntity> centralSettings = db.AppSettingsEntities
            .Where(s => s.Key == SpoolmanSettings.SectionName);
        int cleared = 0;

        // A non-URL settings edit invalidates the SQL guard, but needn't prevent cleanup.
        for (int attempt = 0; attempt < 3; attempt++)
        {
            AppSettingsEntity? settings = await centralSettings.AsNoTracking().SingleOrDefaultAsync(ct).ConfigureAwait(false);
            string? configuredUrl = ReadBaseUrl(settings, configuration, _logger);
            if (string.IsNullOrWhiteSpace(configuredUrl) ||
                CanonicalSpoolIdentity.NormalizeSourceIdentity(configuredUrl) != deletedSource)
            {
                _logger.LogWarning("Skipping cleanup for deleted spool {SpoolId} because the central Spoolman source changed", spoolId);
                return cleared;
            }

            IQueryable<AppSettingsEntity> matchingSettings = settings is null
                ? centralSettings
                : centralSettings.Where(s => s.Id == settings.Id && s.Revision == settings.Revision);
            IQueryable<Toolhead> matching = db.Toolheads.Where(t =>
                t.CurrentSpoolId == spoolId &&
                t.Printer != null && t.Printer.Backend != (int)PrinterBackend.Moonraker);
            matching = settings is null
                ? matching.Where(_ => !matchingSettings.Any())
                : matching.Where(_ => matchingSettings.Any());
            cleared += await ClearMatchingAsync(matching, spoolId, ct).ConfigureAwait(false);
            bool exists = await matchingSettings.AnyAsync(ct).ConfigureAwait(false);
            if (exists == (settings is not null))
            {
                return cleared;
            }
        }

        throw new TimeoutException("Spoolman settings kept changing during local spool cleanup.");
    }

    internal static string? ReadBaseUrl(AppSettingsEntity? settings, IConfiguration configuration, ILogger logger)
    {
        if (!string.IsNullOrWhiteSpace(settings?.SettingsJson))
        {
            try
            {
                if (JsonSerializer.Deserialize<SpoolmanSettings>(settings.SettingsJson) is { } stored)
                {
                    return stored.BaseUrl;
                }
            }
            catch (JsonException ex)
            {
                logger.LogWarning(ex, "Invalid stored Spoolman settings; using configured defaults");
            }
        }

        return configuration[$"{SpoolmanSettings.SectionName}:BaseUrl"];
    }

    private async Task<int> ClearMatchingAsync(IQueryable<Toolhead> matching, int spoolId, CancellationToken ct)
    {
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
