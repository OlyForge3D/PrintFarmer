using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Interfaces;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.AutoDispatch;

/// <summary>
/// Evaluates and fingerprints the filament evidence used by ready-gate dispatch.
/// </summary>
public static class FilamentPreflightEvaluator
{
    internal const string UndeterminedToolheadMessage =
        "The toolhead this job will use could not be determined, so its spool could not be verified.";

    private const string SpoolmanUnavailableMessage =
        "Spoolman is unavailable, so the assigned spool could not be verified.";

    private const string SpoolmanUnreachableMessage =
        "Filament verification failed because Spoolman could not be reached.";

    /// <summary>
    /// Evaluates the spool loaded on the toolhead the reviewed job will use.
    /// </summary>
    /// <param name="printer">Printer being dispatched to.</param>
    /// <param name="toolheads">
    /// Every configured toolhead row for <paramref name="printer"/>. Passed explicitly so a caller
    /// cannot silently fall back to the legacy printer-level spool by forgetting to load them.
    /// </param>
    /// <param name="job">Exact job under review, with its G-code file when available.</param>
    /// <param name="spoolResolver">
    /// Source-aware spool resolver used by Materials bindings. When null, the central
    /// <paramref name="spoolmanService"/> is used.
    /// </param>
    /// <param name="spoolmanService">Central Spoolman fallback.</param>
    /// <param name="logger">Logger for verification failures.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<FilamentCheckResult> CheckAsync(
        Printer printer,
        IReadOnlyCollection<Toolhead> toolheads,
        PrintJob job,
        IFilamentCoverageSpoolResolver? spoolResolver,
        ISpoolmanService? spoolmanService,
        ILogger logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(printer);
        ArgumentNullException.ThrowIfNull(toolheads);
        ArgumentNullException.ThrowIfNull(job);
        ArgumentNullException.ThrowIfNull(logger);

        var result = new FilamentCheckResult
        {
            RequiredWeightG = job.EstimatedFilamentUsage,
            RequiredMaterial = job.RequiredMaterialType,
        };

        SpoolTarget target = ResolveTargetSpool(printer, toolheads, job);
        if (target.UnknownMessage is not null)
        {
            result.Outcome = FilamentCheckOutcome.Unknown;
            result.Message = target.UnknownMessage;
            return result;
        }

        int spoolId = target.SpoolId!.Value;
        if (spoolResolver is null && spoolmanService is null)
        {
            result.Outcome = FilamentCheckOutcome.Unknown;
            result.Message = SpoolmanUnavailableMessage;
            return result;
        }

        try
        {
            SpoolmanSpoolDto? spool;
            if (spoolResolver is not null)
            {
                FilamentCoverageSpoolSnapshot snapshot = await spoolResolver
                    .ResolveSpoolAsync(printer, spoolId, ct)
                    .ConfigureAwait(false);
                spool = snapshot.Spool;
                if (spool is null)
                {
                    result.Outcome = FilamentCheckOutcome.Unknown;
                    result.Message = snapshot.ErrorReason switch
                    {
                        FilamentCoverageSpoolResolver.ReasonSpoolmanUnconfigured =>
                            SpoolmanUnavailableMessage,
                        FilamentCoverageSpoolResolver.ReasonSourceUnavailable =>
                            SpoolmanUnreachableMessage,
                        _ => $"Spool {spoolId} data is unavailable.",
                    };
                    return result;
                }
            }
            else
            {
                spool = await spoolmanService!.GetSpoolByIdAsync(spoolId, ct);
            }

            if (spool is null)
            {
                result.Outcome = FilamentCheckOutcome.Unknown;
                result.Message = $"Spool {spoolId} data is unavailable.";
                return result;
            }

            result.RemainingWeightG = spool.RemainingWeightG;
            result.LoadedMaterial = spool.Material;

            if (string.IsNullOrWhiteSpace(job.RequiredMaterialType))
            {
                result.Outcome = FilamentCheckOutcome.Unknown;
                result.Message =
                    "The queued job does not specify a required filament material.";
                return result;
            }

            if (string.IsNullOrWhiteSpace(spool.Material))
            {
                result.Outcome = FilamentCheckOutcome.Unknown;
                result.Message =
                    "The assigned spool does not specify a filament material.";
                return result;
            }

            if (!string.Equals(
                    job.RequiredMaterialType,
                    spool.Material,
                    StringComparison.OrdinalIgnoreCase))
            {
                result.Outcome = FilamentCheckOutcome.Incompatible;
                result.MaterialMismatch = true;
                result.Message =
                    $"Material mismatch: loaded {spool.Material}, job requires {job.RequiredMaterialType}";
                return result;
            }

            if (!job.EstimatedFilamentUsage.HasValue)
            {
                result.Outcome = FilamentCheckOutcome.Unknown;
                result.Message =
                    "The queued job does not include an estimated filament requirement.";
                return result;
            }

            if (!spool.RemainingWeightG.HasValue)
            {
                result.Outcome = FilamentCheckOutcome.Unknown;
                result.Message =
                    "The assigned spool does not include a remaining filament weight.";
                return result;
            }

            result.Sufficient =
                spool.RemainingWeightG.Value >= job.EstimatedFilamentUsage.Value;
            result.Outcome = result.Sufficient
                ? FilamentCheckOutcome.Compatible
                : FilamentCheckOutcome.Incompatible;
            result.Message = result.Sufficient
                ? $"Filament OK: {spool.RemainingWeightG:F1}g remaining, {job.EstimatedFilamentUsage:F1}g required"
                : $"Insufficient filament: {spool.RemainingWeightG:F1}g remaining, {job.EstimatedFilamentUsage:F1}g required";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(
                ex,
                "[AutoDispatchReadyGate] Filament check failed for printer {PrinterId}",
                printer.Id);
            result.Outcome = FilamentCheckOutcome.Unknown;
            result.Sufficient = false;
            result.Message = SpoolmanUnreachableMessage;
        }

        return result;
    }

    /// <summary>
    /// Selects the spool on the filament source the job will print from, using the same
    /// topology and effective-spool rules as filament coverage. Returns an unknown reason
    /// instead of guessing when the job's toolhead cannot be identified.
    /// </summary>
    private static SpoolTarget ResolveTargetSpool(
        Printer printer,
        IReadOnlyCollection<Toolhead> toolheads,
        PrintJob job)
    {
        List<Toolhead> allToolheads = toolheads.OrderBy(t => t.Index).ToList();
        List<Toolhead> sources = allToolheads
            .Where(t => ToolheadIndexMapper.IsFilamentSource(t, allToolheads))
            .ToList();

        // Printers without materialized filament sources keep the legacy printer-level spool.
        if (sources.Count == 0)
        {
            return printer.CurrentSpoolId is int legacySpoolId
                ? new SpoolTarget(legacySpoolId, null)
                : new SpoolTarget(null, "No spool is assigned to the printer.");
        }

        List<int> usedTools = ParsePerExtruder(job.GcodeFile?.FilamentPerExtruderWeightG)
            ?.Select((grams, index) => (grams, index))
            .Where(entry => entry.grams > 0)
            .Select(entry => entry.index)
            .ToList() ?? [];

        Toolhead? target;
        if (usedTools.Count > 1 || (usedTools.Count == 0 && job.GcodeFile?.ExtruderCount is > 1))
        {
            return new SpoolTarget(
                null,
                "This job uses multiple toolheads, so its spools could not be verified.");
        }

        if (usedTools.Count == 1)
        {
            int gcodeTool = usedTools[0];
            target = sources.FirstOrDefault(t =>
                ToolheadIndexMapper.ToFilamentSourceGcodeToolIndex(t, allToolheads) == gcodeTool);
            if (target is null)
            {
                return new SpoolTarget(
                    null,
                    $"This job uses tool T{gcodeTool}, which is not configured on the printer.");
            }
        }
        else if (sources.Count == 1)
        {
            target = sources[0];
        }
        else
        {
            return new SpoolTarget(null, UndeterminedToolheadMessage);
        }

        int? spoolId = target.CurrentSpoolId ?? (target.IsPrimary ? printer.CurrentSpoolId : null);
        if (spoolId is null)
        {
            int? targetTool = ToolheadIndexMapper.ToFilamentSourceGcodeToolIndex(target, allToolheads);
            return new SpoolTarget(
                null,
                $"No spool is assigned to toolhead T{targetTool ?? target.Index}.");
        }

        return new SpoolTarget(spoolId, null);
    }

    private static double[]? ParsePerExtruder(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<double[]>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record SpoolTarget(int? SpoolId, string? UnknownMessage);

    /// <summary>
    /// Produces a stable fingerprint of every operator-visible filament-check field.
    /// </summary>
    public static byte[] ComputeVersion(FilamentCheckResult check)
    {
        ArgumentNullException.ThrowIfNull(check);

        string remainingWeight = check.RemainingWeightG?.ToString(
            "R",
            CultureInfo.InvariantCulture) ?? string.Empty;
        string requiredWeight = check.RequiredWeightG?.ToString(
            "R",
            CultureInfo.InvariantCulture) ?? string.Empty;
        string canonical = string.Join(
            "\u001f",
            ((int)check.Outcome).ToString(CultureInfo.InvariantCulture),
            check.Sufficient ? "1" : "0",
            check.MaterialMismatch ? "1" : "0",
            check.LoadedMaterial ?? string.Empty,
            check.RequiredMaterial ?? string.Empty,
            remainingWeight,
            requiredWeight,
            check.Message ?? string.Empty);
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    }
}
