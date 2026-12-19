using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Services.Gcode.PrinterFiles;

/// <summary>Durable due-work rules for background per-file enrichment under the idle catalog lease.</summary>
public static class PrinterFileEnrichmentSchedule
{
    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(15),
        TimeSpan.FromMinutes(60),
    ];

    // Must follow RetryDelays: static initializers run in declaration order.
    private static readonly TimeSpan[] BudgetExhaustionDelays =
    [
        .. RetryDelays,
        TimeSpan.FromHours(6),
        TimeSpan.FromDays(1),
        TimeSpan.FromDays(7),
    ];

    /// <summary>Failure count at which the short retry ladder reaches its final step.</summary>
    public static int ShortRetrySteps => RetryDelays.Length;

    /// <summary>
    /// Current-authority, available locations needing work: legacy rows without enrichment, pending
    /// outcomes, older extractors, or elapsed retry/revalidation times.
    /// </summary>
    public static IQueryable<PrinterFileLocation> DueQuery(
        AppDbContext db, Guid printerId, long configurationGeneration, long mutationGeneration, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.PrinterFileLocations.Where(location =>
            location.SourcePrinterId == printerId &&
            location.RegisteredPrinterId == printerId &&
            location.Availability == PrinterFileAvailability.Available &&
            location.ConfigurationGeneration == configurationGeneration &&
            location.MutationGeneration == mutationGeneration &&
            !db.PrinterFileEnrichments.Any(row => row.LocationId == location.Id &&
                row.MetadataState != PrinterFileEnrichmentState.Pending &&
                row.ThumbnailState != PrinterFileEnrichmentState.Pending &&
                row.ExtractorVersion >= PrinterFileEnrichmentLimits.ExtractorVersion &&
                row.NextAttemptAtUtc > now));
    }

    /// <summary>Fair order: never-attempted first, then oldest eligibility, then a stable key.</summary>
    public static IQueryable<PrinterFileLocation> DueLocations(
        AppDbContext db, Guid printerId, long configurationGeneration, long mutationGeneration, DateTime now) =>
        DueQuery(db, printerId, configurationGeneration, mutationGeneration, now)
            .OrderBy(location => db.PrinterFileEnrichments
                .Where(row => row.LocationId == location.Id)
                .Select(row => (DateTime?)row.NextAttemptAtUtc)
                .FirstOrDefault() ?? DateTime.MinValue)
            .ThenBy(location => location.Id);

    public static Task<bool> AnyDueAsync(
        AppDbContext db, Guid printerId, long configurationGeneration, long mutationGeneration, DateTime now,
        CancellationToken ct = default) =>
        DueQuery(db, printerId, configurationGeneration, mutationGeneration, now).AnyAsync(ct);

    /// <summary>Printers with due enrichment under their current scan-state authority, in one bounded query.</summary>
    public static Task<List<Guid>> DuePrinterIdsAsync(AppDbContext db, DateTime now, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        return db.PrinterFileScanStates
            .Where(state => state.Enabled && db.PrinterFileLocations.Any(location =>
                location.SourcePrinterId == state.SourcePrinterId &&
                location.RegisteredPrinterId == state.SourcePrinterId &&
                location.Availability == PrinterFileAvailability.Available &&
                location.ConfigurationGeneration == state.ConfigurationGeneration &&
                location.MutationGeneration == state.MutationGeneration &&
                !db.PrinterFileEnrichments.Any(row => row.LocationId == location.Id &&
                    row.MetadataState != PrinterFileEnrichmentState.Pending &&
                    row.ThumbnailState != PrinterFileEnrichmentState.Pending &&
                    row.ExtractorVersion >= PrinterFileEnrichmentLimits.ExtractorVersion &&
                    row.NextAttemptAtUtc > now)))
            .Select(state => state.SourcePrinterId)
            .ToListAsync(ct);
    }

    /// <summary>Most recent per-file enrichment attempt for each printer; it survives lease release, unlike lease expiry.</summary>
    public static async Task<Dictionary<Guid, DateTime?>> LastAttemptByPrinterAsync(
        AppDbContext db, IReadOnlyCollection<Guid> printerIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(printerIds);
        if (printerIds.Count == 0)
        {
            return [];
        }

        return await db.PrinterFileEnrichments
            .Where(row => printerIds.Contains(row.Location.SourcePrinterId))
            .GroupBy(row => row.Location.SourcePrinterId)
            .Select(group => new { PrinterId = group.Key, LastAttemptAtUtc = group.Max(row => row.LastAttemptAtUtc) })
            .ToDictionaryAsync(x => x.PrinterId, x => x.LastAttemptAtUtc, ct);
    }

    public static bool IsDue(PrinterFileEnrichment? row, DateTime now) =>
        row is null ||
        row.MetadataState == PrinterFileEnrichmentState.Pending ||
        row.ThumbnailState == PrinterFileEnrichmentState.Pending ||
        row.ExtractorVersion < PrinterFileEnrichmentLimits.ExtractorVersion ||
        row.NextAttemptAtUtc <= now;

    /// <summary>
    /// Reasons that an unchanged source reproduces on every attempt because it cannot be read within the per-file
    /// deadline or request/byte budget, unlike connectivity failures.
    /// </summary>
    public static bool IsBudgetExhaustion(string? reason) =>
        reason is "deadline" or "request_limit" or "response_limit";

    /// <summary>
    /// Settled outcomes for a source with change evidence (modified time, provider version or digest) are reacquired
    /// when the catalog observes a change, the extractor version changes, or force refresh; the long interval is
    /// only a safety net. Sources without such evidence keep the daily revalidation.
    /// </summary>
    public static TimeSpan RevalidationDelay(PrinterFileLocation location)
    {
        ArgumentNullException.ThrowIfNull(location);
        return location.ModifiedValue is not null || location.ProviderVersion is not null ||
            location.ProviderDigest is not null
            ? PrinterFileEnrichmentLimits.StableRevalidationInterval
            : PrinterFileEnrichmentLimits.RevalidationInterval;
    }

    /// <summary>Bounded 1/5/15/60 minute backoff with deterministic per-file jitter of up to 20 percent.</summary>
    public static TimeSpan RetryDelay(Guid locationId, int consecutiveFailures) =>
        Jitter(locationId, consecutiveFailures, RetryDelays);

    /// <summary>
    /// Backoff for repeated budget exhaustion: the transient ladder, then 6 hours, 1 day and at most 7 days, so an
    /// unchanged file that cannot be read in budget stops consuming printer bandwidth without being abandoned.
    /// </summary>
    public static TimeSpan BudgetExhaustionDelay(Guid locationId, int consecutiveFailures) =>
        Jitter(locationId, consecutiveFailures, BudgetExhaustionDelays);

    private static TimeSpan Jitter(Guid locationId, int consecutiveFailures, TimeSpan[] delays)
    {
        TimeSpan delay = delays[Math.Clamp(consecutiveFailures, 1, delays.Length) - 1];
        byte[] bytes = locationId.ToByteArray();
        uint seed = BitConverter.ToUInt32(bytes, 0) ^ (uint)consecutiveFailures;
        double fraction = (seed % 1000) / 1000d;
        return delay * (1 - (fraction * 0.2));
    }
}
