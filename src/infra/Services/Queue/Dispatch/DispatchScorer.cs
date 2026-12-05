using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Dtos.PrintQueue;
using Farm.Infrastructure.Services.AutoTagging;
using Farm.Infrastructure.Services.Mutations;
using Farm.Infrastructure.Services.OperatorFeatures;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Services.Spoolman;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Farm.Infrastructure.Services.Queue.Dispatch;

/// <summary>
/// Scores and ranks candidate printers for a print job using weighted multi-factor analysis.
/// Hard requirements eliminate printers; soft factors produce a weighted average score.
/// </summary>
/// <remarks>
/// The per-tool loadout factor (issue #711, F6) is only applied when the
/// <see cref="OperatorFeature.MultiSlotFallback"/> operator feature is enabled. The gate is
/// optional so unit tests can construct the scorer directly without a gate (treated as
/// enabled); production DI always supplies it (issue #711, FIX E).
/// <para>
/// When a coverage service is supplied and a job's per-tool requirements carry gram estimates
/// (issue #711, F6, Finding 4), the per-tool factor additionally cross-references #709
/// loaded-spool remaining grams: a slot short of the estimated grams is discounted proportionally
/// (or credited at a reduced weight when a configured fallback member covers the shortfall), and
/// the shortfall is surfaced in the factor's explanation. Both dependencies are optional so unit
/// tests and callers without coverage keep the material-only behaviour.
/// </para>
/// </remarks>
public partial class DispatchScorer(
    AppDbContext db,
    ILogger<DispatchScorer> logger,
    IOperatorFeatureGate? featureGate = null,
    IFilamentCoverageService? coverageService = null,
    IFilamentFallbackGroupResolver? fallbackService = null,
    IMutationWatermarkReader? watermarkReader = null) : IDispatchScorerWithOrigin, IBedClearConfirmedDispatchScorer, IJobCompatibilitySummarizer, IPrinterFileTargetValidator
{
    // Factor weight constants
    private const double WeightMaterialMatch = 100;
    private const double WeightNozzleDiameter = 100;
    private const double WeightBuildVolume = 50;
    private const double WeightEnclosure = 80;
    private const double WeightNozzleHardness = 80;
    private const double WeightModelMatch = 60;
    private const double WeightQueueDepth = 30;
    private const double WeightPreferred = 40;
    private const double WeightColorMatch = 20;

    private const double NozzleDiameterTolerance = 0.01;
    private const double WeightPerToolLoadout = 60;

    // A configured fallback member with enough grams keeps the tool viable via auto-switch, but
    // the switch is a dependency (not the primary slot), so it is credited below a full match.
    private const double FallbackGramsDiscount = 0.6;

    public async Task<List<DispatchScore>> ScorePrintersForJobAsync(Guid jobId, CancellationToken ct = default)
    {
        DispatchScoreResult result = await ScorePrintersForJobWithOriginAsync(jobId, ct).ConfigureAwait(false);
        return [.. result.Scores];
    }

    /// <summary>
    /// Scores a single candidate printer for a job without loading or scoring the rest of the
    /// fleet (issue #1705). This is the targeted counterpart to
    /// <see cref="ScorePrintersForJobAsync"/>, used by the auto-dispatch selection loop which only
    /// ever needs one printer's result and previously paid for the whole fleet's score to get it.
    /// <para>
    /// Returns <see langword="null"/> when the job does not exist, or when the printer does not
    /// exist or is not enabled — mirroring exactly what filtering
    /// <see cref="ScorePrintersForJobAsync"/>'s result down to <paramref name="printerId"/> would
    /// yield, since disabled printers are excluded from the fleet query entirely rather than
    /// scored and eliminated. This equivalence (same <see cref="DispatchScore.TotalScore"/>,
    /// <see cref="DispatchScore.Eliminated"/>, and elimination reasons as the corresponding fleet
    /// entry) is covered by dedicated equivalence tests and must be preserved by any future change
    /// to either path — see the caveats on issue #1705.
    /// </para>
    /// </summary>
    public Task<DispatchScore?> ScorePrinterForJobAsync(
        Guid jobId,
        Guid printerId,
        CancellationToken ct = default) =>
        ScoreSinglePrinterForJobAsync(jobId, printerId, bedClearConfirmed: false, ct);

    /// <inheritdoc />
    public Task<DispatchScore?> ScorePrinterForBedClearConfirmedJobAsync(
        Guid jobId,
        Guid printerId,
        CancellationToken ct = default) =>
        ScoreSinglePrinterForJobAsync(jobId, printerId, bedClearConfirmed: true, ct);

    private async Task<DispatchScore?> ScoreSinglePrinterForJobAsync(
        Guid jobId,
        Guid printerId,
        bool bedClearConfirmed,
        CancellationToken ct)
    {
        JobScoringContext context = await LoadJobScoringContextAsync(jobId, ct).ConfigureAwait(false);
        if (context.Job is null)
        {
            logger.LogWarning("Dispatch scorer: job {JobId} not found", jobId);
            return null;
        }

        List<Printer> printers = await LoadPrintersAsync(printerId, ct).ConfigureAwait(false);
        Printer? printer = printers.SingleOrDefault();
        if (printer is null)
        {
            return null;
        }

        Dictionary<Guid, int> queueDepths = await LoadQueueDepthsAsync(printerId, ct).ConfigureAwait(false);

        Dictionary<(Guid PrinterId, int Tool), PerToolGramsContext>? gramsContexts = null;
        if (context.GramsAware && coverageService is not null)
        {
            gramsContexts = await BuildPerToolGramsContextAsync(
                    printers,
                    context.Job.RequiredMaterialsPerTool!,
                    context.RequiredOrigins,
                    ct)
                .ConfigureAwait(false);
        }

        return ScorePrinter(
            context.Job,
            printer,
            context.RequiredFilament,
            queueDepths,
            context.ClusterMateNames,
            context.MultiSlotEnabled,
            context.GramsAware,
            gramsContexts,
            bedClearConfirmed);
    }

    public async Task<DispatchScoreResult> ScorePrintersForJobWithOriginAsync(
        Guid jobId,
        CancellationToken ct = default)
    {
        JobScoringContext context = await LoadJobScoringContextAsync(jobId, ct).ConfigureAwait(false);
        if (context.Job is null)
        {
            logger.LogWarning("Dispatch scorer: job {JobId} not found", jobId);
            return new DispatchScoreResult([], context.OriginWatermark);
        }

        // Pre-filter: get all enabled, non-maintenance printers with toolheads
        List<Printer> printers = await LoadPrintersAsync(printerId: null, ct).ConfigureAwait(false);

        // Batch-load queue depths for all printers in one query
        Dictionary<Guid, int> queueDepths = await LoadQueueDepthsAsync(printerId: null, ct).ConfigureAwait(false);

        List<DispatchScore> results = [];

        // Batch-load per-tool usable coverage and fallback chains only when the feature is on and
        // the job carries gram estimates. Missing/failed coverage remains material-only with an
        // explicit "coverage unknown" explanation.
        Dictionary<(Guid PrinterId, int Tool), PerToolGramsContext>? gramsContexts = null;
        if (context.GramsAware && coverageService is not null)
        {
            gramsContexts = await BuildPerToolGramsContextAsync(
                    printers,
                    context.Job.RequiredMaterialsPerTool!,
                    context.RequiredOrigins,
                    ct)
                .ConfigureAwait(false);
        }

        foreach (Printer printer in printers)
        {
            DispatchScore score = ScorePrinter(
                context.Job,
                printer,
                context.RequiredFilament,
                queueDepths,
                context.ClusterMateNames,
                context.MultiSlotEnabled,
                context.GramsAware,
                gramsContexts);
            results.Add(score);
        }

        // Sort: non-eliminated by score descending, then eliminated at the end
        results.Sort((a, b) =>
        {
            if (a.Eliminated != b.Eliminated)
            {
                return a.Eliminated ? 1 : -1;
            }

            return b.TotalScore.CompareTo(a.TotalScore);
        });

        logger.LogDebug(
            "Dispatch scorer: job {JobId} scored {Count} printers, {Eliminated} eliminated",
            jobId, results.Count, results.Count(r => r.Eliminated));

        return new DispatchScoreResult(
            results,
            OriginWatermark.Combine([.. context.RequiredOrigins]));
    }

    /// <summary>
    /// Summarizes printer compatibility for unassigned queued jobs (issue #3280) by running the
    /// same <see cref="ScorePrinter"/> evaluation, with the same inputs (queue depths,
    /// multi-slot feature gate, per-tool gram coverage), used for dispatch against every enabled
    /// printer. A printer is compatible when no hard-requirement factor other than availability
    /// eliminates it. It is ready when it is not eliminated and its total score meets the
    /// configured <see cref="DispatchSettings.MinimumScoreThreshold"/> — the same predicate the
    /// auto-dispatch and batch-dispatch selection loops apply.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, PrinterCompatibilitySummaryDto>> SummarizeCompatibilityAsync(
        IReadOnlyCollection<Guid> jobIds,
        CancellationToken ct = default)
    {
        Dictionary<Guid, PrinterCompatibilitySummaryDto> summaries = [];
        if (jobIds.Count == 0)
        {
            return summaries;
        }

        Guid[] ids = [.. jobIds.Distinct()];
        List<PrintJob> jobs = await db.PrintJobs
            .Include(j => j.GcodeFile)
                .ThenInclude(g => g!.PrinterModel)
            .AsNoTracking()
            .Where(j => ids.Contains(j.Id)
                && j.Status == PrintJobStatus.Queued
                && j.AssignedPrinterId == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (jobs.Count == 0)
        {
            return summaries;
        }

        List<Printer> printers = await LoadPrintersAsync(printerId: null, ct).ConfigureAwait(false);
        Dictionary<Guid, int> queueDepths = await LoadQueueDepthsAsync(printerId: null, ct).ConfigureAwait(false);
        bool multiSlotEnabled = featureGate is null
            || await featureGate.IsEnabledAsync(OperatorFeature.MultiSlotFallback, ct).ConfigureAwait(false);
        DispatchSettings? settings = await db.DispatchSettings.AsNoTracking().FirstOrDefaultAsync(ct).ConfigureAwait(false);
        double minimumScoreThreshold = settings?.MinimumScoreThreshold ?? 0;
        Dictionary<string, FilamentType?> filamentByMaterial = new(StringComparer.Ordinal);
        Dictionary<string, HashSet<string>> clusterMatesByMaterial = new(StringComparer.Ordinal);

        foreach (PrintJob job in jobs)
        {
            IReadOnlyList<PrintJobToolMaterialRequirement>? perToolReqs = job.RequiredMaterialsPerTool;
            bool gramsAware = multiSlotEnabled
                && perToolReqs is { Count: > 0 }
                && perToolReqs.Any(r => r.EstimatedGrams is > 0);
            Dictionary<(Guid PrinterId, int Tool), PerToolGramsContext>? gramsContexts = null;
            if (gramsAware && coverageService is not null)
            {
                gramsContexts = await BuildPerToolGramsContextAsync(printers, perToolReqs!, [], ct)
                    .ConfigureAwait(false);
            }

            string? requiredMaterial = job.RequiredMaterialType ?? job.GcodeFile?.RequiredMaterial;
            FilamentType? requiredFilament = null;
            HashSet<string> clusterMateNames = [];
            if (!string.IsNullOrWhiteSpace(requiredMaterial))
            {
                if (!filamentByMaterial.TryGetValue(requiredMaterial, out requiredFilament))
                {
                    requiredFilament = await db.FilamentTypes
                        .AsNoTracking()
                        .FirstOrDefaultAsync(f => f.Name == requiredMaterial && f.IsActive, ct)
                        .ConfigureAwait(false);
                    filamentByMaterial[requiredMaterial] = requiredFilament;
                }

                if (!clusterMatesByMaterial.TryGetValue(requiredMaterial, out clusterMateNames!))
                {
                    clusterMateNames = await GetClusterMateNamesAsync(requiredMaterial, ct).ConfigureAwait(false);
                    clusterMatesByMaterial[requiredMaterial] = clusterMateNames;
                }
            }

            int compatible = 0;
            int ready = 0;
            Dictionary<string, int> excluded = new(StringComparer.Ordinal);
            foreach (Printer printer in printers)
            {
                DispatchScore score = ScorePrinter(
                    job,
                    printer,
                    requiredFilament,
                    queueDepths,
                    clusterMateNames,
                    multiSlotEnabled,
                    gramsAware,
                    gramsContexts);

                bool failsConstraint = false;
                foreach ((string factorName, FactorScore factor) in score.ScoreBreakdown)
                {
                    if (factor is { IsHardRequirement: true, Score: 0 } && factorName != "Availability")
                    {
                        failsConstraint = true;
                        excluded[factorName] = excluded.GetValueOrDefault(factorName) + 1;
                    }
                }

                if (!failsConstraint)
                {
                    compatible++;
                    if (!score.Eliminated && score.ThresholdScore >= minimumScoreThreshold)
                    {
                        ready++;
                    }
                }
            }

            summaries[job.Id] = new PrinterCompatibilitySummaryDto
            {
                EvaluatedPrinterCount = printers.Count,
                CompatiblePrinterCount = compatible,
                ReadyPrinterCount = ready,
                Basis = new PrinterCompatibilityBasisDto
                {
                    RequiredMaterial = string.IsNullOrWhiteSpace(requiredMaterial) ? null : requiredMaterial,
                    RequiredNozzleDiameter = job.RequiredNozzleDiameter ?? (decimal?)job.GcodeFile?.RequiredNozzleDiameter,
                    RequiresEnclosure = requiredFilament?.NeedsEnclosure ?? false,
                    RequiresHardenedNozzle = requiredFilament?.IsAbrasive ?? false,
                    PrinterGroupId = job.GcodeFile?.PrinterGroupId,
                    BuildVolumeEnforced = false,
                },
                ExcludedBy = [.. excluded
                    .OrderBy(e => e.Key, StringComparer.Ordinal)
                    .Select(e => new PrinterCompatibilityExclusionDto { Constraint = e.Key, PrinterCount = e.Value })],
            };
        }

        return summaries;
    }

    /// <summary>
    /// Job-scoped context shared by both the fleet-wide and targeted single-printer scoring
    /// paths: the job itself, its resolved required-filament/cluster-mate lookups, the
    /// multi-slot-fallback feature gate result, and the origin watermark bookkeeping. Loading
    /// this once and reusing it for both paths is what keeps them from drifting apart.
    /// </summary>
    private readonly record struct JobScoringContext(
        PrintJob? Job,
        FilamentType? RequiredFilament,
        HashSet<string> ClusterMateNames,
        bool MultiSlotEnabled,
        bool GramsAware,
        long? OriginWatermark,
        List<long?> RequiredOrigins);

    private async Task<JobScoringContext> LoadJobScoringContextAsync(Guid jobId, CancellationToken ct)
    {
        long? originWatermark = await OriginWatermark
            .CaptureAsync(watermarkReader, logger, "dispatch scoring", ct)
            .ConfigureAwait(false);
        List<long?> requiredOrigins = [originWatermark];

        PrintJob? job = await db.PrintJobs
            .Include(j => j.GcodeFile)
                .ThenInclude(g => g!.PrinterModel)
            .AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId, ct);

        if (job is null)
        {
            return new JobScoringContext(null, null, [], false, false, originWatermark, requiredOrigins);
        }

        // Resolve the required material's FilamentType for enclosure/abrasive checks
        FilamentType? requiredFilament = null;
        string? requiredMaterial = job.RequiredMaterialType ?? job.GcodeFile?.RequiredMaterial;
        if (!string.IsNullOrWhiteSpace(requiredMaterial))
        {
            requiredFilament = await db.FilamentTypes
                .AsNoTracking()
                .FirstOrDefaultAsync(f => f.Name == requiredMaterial && f.IsActive, ct);
        }

        // Pre-load cluster mate names for the required material (used for fallback matching)
        HashSet<string> clusterMateNames = [];
        if (!string.IsNullOrWhiteSpace(requiredMaterial))
        {
            clusterMateNames = await GetClusterMateNamesAsync(requiredMaterial, ct);
        }

        bool multiSlotEnabled = featureGate is null
            || await featureGate.IsEnabledAsync(OperatorFeature.MultiSlotFallback, ct).ConfigureAwait(false);

        IReadOnlyList<PrintJobToolMaterialRequirement>? perToolReqs = job.RequiredMaterialsPerTool;
        bool gramsAware = multiSlotEnabled
            && perToolReqs is { Count: > 0 }
            && perToolReqs.Any(r => r.EstimatedGrams is > 0);

        return new JobScoringContext(
            job,
            requiredFilament,
            clusterMateNames,
            multiSlotEnabled,
            gramsAware,
            originWatermark,
            requiredOrigins);
    }

    /// <summary>
    /// Loads enabled printers with the full graph the scorer needs. When
    /// <paramref name="printerId"/> is supplied, the query is restricted to that single printer
    /// (issue #1705 targeted path) instead of loading the whole fleet — the filter is applied
    /// identically to the fleet pre-filter (<c>IsEnabled</c>) so a disabled or missing printer
    /// yields an empty list here exactly as it would be absent from the fleet result.
    /// </summary>
    private async Task<List<Printer>> LoadPrintersAsync(Guid? printerId, CancellationToken ct)
    {
        IQueryable<Printer> query = db.Printers
            .Include(p => p.Model)
                .ThenInclude(m => m!.SupportedFilamentTypes)
            .Include(p => p.Model)
                .ThenInclude(m => m!.Aliases)
            .Include(p => p.Toolheads)
                .ThenInclude(t => t.NozzleModel)
                    .ThenInclude(n => n!.NozzleMaterial)
            .Include(p => p.DispatchState)
            .AsSplitQuery()
            .AsNoTracking()
            .Where(p => p.IsEnabled);

        if (printerId is Guid id)
        {
            query = query.Where(p => p.Id == id);
        }

        return await query.ToListAsync(ct);
    }

    /// <summary>
    /// Batch-loads queue depths (jobs assigned and still active) keyed by printer id. When
    /// <paramref name="printerId"/> is supplied, restricts the count to that printer so the
    /// targeted scoring path (issue #1705) never scans the whole fleet's queue depths just to
    /// read one entry.
    /// </summary>
    private async Task<Dictionary<Guid, int>> LoadQueueDepthsAsync(Guid? printerId, CancellationToken ct)
    {
        IQueryable<PrintJob> query = db.PrintJobs
            .Where(j => j.AssignedPrinterId != null
                && j.Status != PrintJobStatus.Completed
                && j.Status != PrintJobStatus.Failed
                && j.Status != PrintJobStatus.Cancelled);

        if (printerId is Guid id)
        {
            query = query.Where(j => j.AssignedPrinterId == id);
        }

        return await query
            .GroupBy(j => j.AssignedPrinterId!.Value)
            .ToDictionaryAsync(g => g.Key, g => g.Count(), ct);
    }

    private DispatchScore ScorePrinter(
        PrintJob job,
        Printer printer,
        FilamentType? requiredFilament,
        Dictionary<Guid, int> queueDepths,
        HashSet<string> clusterMateNames,
        bool multiSlotEnabled,
        bool gramsAware,
        IReadOnlyDictionary<(Guid PrinterId, int Tool), PerToolGramsContext>? gramsContexts,
        bool bedClearConfirmed = false)
    {
        Dictionary<string, FactorScore> breakdown = [];
        List<string> eliminationReasons = [];
        bool eliminated = false;

        // Factor 9 (pre-filter): Printer Availability
        FactorScore availabilityScore = ScoreAvailability(printer, bedClearConfirmed);
        breakdown["Availability"] = availabilityScore;
        if (availabilityScore is { IsHardRequirement: true, Score: 0 })
        {
            eliminated = true;
            if (availabilityScore.EliminationReason is not null)
            {
                eliminationReasons.Add(availabilityScore.EliminationReason);
            }
        }

        // Factor 1: Material Match (advisory, issue #3947 — ranks but never eliminates)
        string? requiredMaterial = job.RequiredMaterialType ?? job.GcodeFile?.RequiredMaterial;
        FactorScore materialScore = ScoreMaterialMatch(printer, requiredMaterial, clusterMateNames);
        breakdown["MaterialMatch"] = materialScore;

        // Factor 1b: Per-Tool Loadout (issue #711, F6). One explainable factor per required
        // tool from #710 toolRequirements, cross-referenced with per-toolhead loaded-spool
        // state from #709 (Toolhead.CurrentMaterial / CurrentSpoolId). This is a soft factor
        // — it never eliminates a candidate on its own because the operator can still swap
        // filament — but it explains why the raw material match may over- or under-score
        // multi-material jobs.
        IReadOnlyList<PrintJobToolMaterialRequirement>? perToolReqs = job.RequiredMaterialsPerTool;
        if (multiSlotEnabled && perToolReqs is { Count: > 0 })
        {
            // Printer-wide grams ledger (Finding H4): each source/fallback toolhead's usable
            // coverage is a finite shared pool. Allocating it per requirement in a deterministic
            // order (by G-code tool index) prevents two requirements from each claiming the full
            // grams of the same spool.
            Dictionary<Guid, double> gramsLedger = [];
            foreach (PrintJobToolMaterialRequirement req in perToolReqs.OrderBy(r => r.Tool))
            {
                PerToolGramsContext? gramsContext = null;
                gramsContexts?.TryGetValue((printer.Id, req.Tool), out gramsContext);
                FactorScore toolFactor = ScorePerToolLoadout(
                    printer,
                    req,
                    gramsAware,
                    gramsContext,
                    gramsLedger);
                breakdown[$"PerToolLoadout.T{req.Tool}"] = toolFactor;
            }
        }

        // Factor 2: Nozzle Diameter Match
        decimal? requiredNozzle = job.RequiredNozzleDiameter ?? (decimal?)job.GcodeFile?.RequiredNozzleDiameter;
        FactorScore nozzleScore = ScoreNozzleDiameter(printer, requiredNozzle);
        breakdown["NozzleDiameter"] = nozzleScore;
        if (nozzleScore is { IsHardRequirement: true, Score: 0 })
        {
            eliminated = true;
            if (nozzleScore.EliminationReason is not null)
            {
                eliminationReasons.Add(nozzleScore.EliminationReason);
            }
        }

        // Factor 3: Build Volume Fit
        FactorScore volumeScore = ScoreBuildVolume(printer, job.GcodeFile);
        breakdown["BuildVolume"] = volumeScore;

        // Factor 4: Enclosure (advisory, issue #3947)
        FactorScore enclosureScore = ScoreEnclosure(printer, requiredFilament);
        breakdown["Enclosure"] = enclosureScore;

        // Factor 5: Nozzle Hardness (advisory, issue #3947)
        FactorScore hardnessScore = ScoreNozzleHardness(printer, requiredFilament);
        breakdown["NozzleHardness"] = hardnessScore;

        // Factor 6: Printer Model Match
        // Updated: Uses PrinterGroup hard-elimination when GcodeFile has a group assigned.
        // If gcode has a PrinterGroupId, the candidate MUST be in that group or be eliminated.
        FactorScore modelScore = ScoreModelMatch(printer, job.GcodeFile);
        breakdown["ModelMatch"] = modelScore;

        // Slice target is a hard requirement (issue #3947): G-code sliced for another model must
        // never be dispatched to this printer. A G-code PrinterGroup assignment supersedes the
        // model check (the group is the operator's explicit compatibility declaration).
        if (modelScore is { IsHardRequirement: true, Score: 0 })
        {
            eliminated = true;
            if (modelScore.EliminationReason is not null)
            {
                eliminationReasons.Add(modelScore.EliminationReason);
            }
        }

        // Factor 10: Printer Group (hard elimination)
        FactorScore groupScore = ScorePrinterGroup(printer, job.GcodeFile);
        breakdown["PrinterGroup"] = groupScore;
        if (groupScore is { IsHardRequirement: true, Score: 0 })
        {
            eliminated = true;
            if (groupScore.EliminationReason is not null)
            {
                eliminationReasons.Add(groupScore.EliminationReason);
            }
        }

        // Factor 7: Queue Depth
        int depth = queueDepths.GetValueOrDefault(printer.Id, 0);
        FactorScore queueScore = ScoreQueueDepth(depth);
        breakdown["QueueDepth"] = queueScore;

        // Factor 8: Preferred Printer
        FactorScore preferredScore = ScorePreferred(printer.Id, job.PreferredPrinterIds, job.ExcludedPrinterIds);
        breakdown["Preferred"] = preferredScore;
        if (preferredScore is { IsHardRequirement: true, Score: 0 })
        {
            eliminated = true;
            if (preferredScore.EliminationReason is not null)
            {
                eliminationReasons.Add(preferredScore.EliminationReason);
            }
        }

        // Factor 11: Color Match (soft preference)
        FactorScore colorScore = ScoreColorMatch(printer, job);
        breakdown["ColorMatch"] = colorScore;

        // Calculate weighted average: Σ(score × weight) / Σ(weights)
        double totalScore = 0;
        double eligibilityScore = 0;
        if (!eliminated)
        {
            double weightedSum = breakdown.Values.Sum(f => f.WeightedScore);
            double totalWeight = breakdown.Values.Sum(f => f.Weight);
            totalScore = totalWeight > 0 ? weightedSum / totalWeight : 0;

            // Material, loaded-spool and hardware-for-material factors only rank printers;
            // they must never push an otherwise eligible printer below the configured
            // minimum score threshold (issue #3947). The eligibility score treats those
            // factors as fully satisfied, so it equals TotalScore for a matching printer and
            // only neutralises their penalties for a mismatched one.
            double eligibilitySum = breakdown.Sum(pair => IsAdvisoryFilamentFactor(pair.Key)
                ? pair.Value.Weight * 100
                : pair.Value.WeightedScore);
            eligibilityScore = totalWeight > 0 ? eligibilitySum / totalWeight : 0;
        }

        return new DispatchScore(
            printer.Id,
            printer.Name,
            Math.Round(totalScore, 2),
            breakdown,
            eliminated,
            eliminationReasons)
        {
            EligibilityScore = Math.Round(eligibilityScore, 2),
        };
    }

    private static bool IsAdvisoryFilamentFactor(string factorName) =>
        factorName is "MaterialMatch" or "Enclosure" or "NozzleHardness" or "ColorMatch"
        || factorName.StartsWith("PerToolLoadout.", StringComparison.Ordinal);

    private static FactorScore ScoreAvailability(Printer printer, bool bedClearConfirmed)
    {
        List<string> issues = [];
        if (!printer.IsAvailable)
        {
            issues.Add("not available");
        }

        if (printer.InMaintenance)
        {
            issues.Add("in maintenance");
        }

        if (!printer.IsEnabled)
        {
            issues.Add("disabled");
        }

        // Only the bed-clear confirmation handoff for this exact printer may release this gate.
        if (!bedClearConfirmed &&
            (printer.DispatchState?.AutoDispatchState ?? AutoDispatchState.None) == AutoDispatchState.PendingReady)
        {
            issues.Add("waiting for bed clear confirmation");
        }

        if (issues.Count > 0)
        {
            string reason = $"Printer is {string.Join(", ", issues)}";
            return new FactorScore("Availability", 0, 0, 0, true, reason);
        }

        // Availability is a pre-filter, contributes zero weight to the score
        return new FactorScore("Availability", 100, 0, 0, true);
    }

    private async Task<Dictionary<(Guid PrinterId, int Tool), PerToolGramsContext>>
        BuildPerToolGramsContextAsync(
            List<Printer> printers,
            IReadOnlyList<PrintJobToolMaterialRequirement> perToolReqs,
            List<long?> requiredOrigins,
            CancellationToken ct)
    {
        Dictionary<(Guid PrinterId, int Tool), PerToolGramsContext> contexts = [];

        FleetFilamentCoverageDto fleet;
        try
        {
            FilamentCoverageResult<FleetFilamentCoverageDto> coverageResult =
                await coverageService!.GetForFleetWithOriginAsync(ct).ConfigureAwait(false);
            fleet = coverageResult.Value;
            requiredOrigins.Add(coverageResult.OriginWatermark);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Dispatch scorer: fleet coverage load failed; per-tool grams checks skipped");
            requiredOrigins.Add(null);
            return contexts;
        }

        Dictionary<Guid, PrinterFilamentCoverageDto> coverageByPrinter =
            fleet.Printers.ToDictionary(p => p.PrinterId);
        IReadOnlyDictionary<FilamentFallbackLookupKey, FilamentFallbackResolution> fallbacks =
            new Dictionary<FilamentFallbackLookupKey, FilamentFallbackResolution>();
        if (fallbackService is not null)
        {
            try
            {
                fallbacks = await fallbackService
                    .GetAvailableFallbacksAsync(printers.Select(p => p.Id), ct)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    ex,
                    "Dispatch scorer: fallback-chain batch load failed; source usable coverage retained");
                requiredOrigins.Add(null);
            }
        }

        foreach (Printer printer in printers)
        {
            if (!coverageByPrinter.TryGetValue(printer.Id, out PrinterFilamentCoverageDto? coverage))
            {
                continue; // coverage unknown for this printer → material-only path
            }

            Dictionary<int, ToolheadCoverageDto> coverageByIndex = coverage.Toolheads
                .GroupBy(t => t.ToolheadIndex)
                .ToDictionary(g => g.Key, g => g.First());
            Dictionary<Guid, ToolheadCoverageDto> coverageByToolheadId = coverage.Toolheads
                .Where(t => t.ToolheadId.HasValue)
                .ToDictionary(t => t.ToolheadId!.Value);

            foreach (PrintJobToolMaterialRequirement req in perToolReqs)
            {
                if (req.EstimatedGrams is not double estimated
                    || estimated <= 0
                    || string.IsNullOrWhiteSpace(req.MaterialType))
                {
                    continue;
                }

                Toolhead? indexed = MatchIndexedToolhead(printer, req.Tool);
                bool exactMatch = indexed is not null
                    && !string.IsNullOrWhiteSpace(indexed.CurrentMaterial)
                    && string.Equals(
                        indexed.CurrentMaterial,
                        req.MaterialType,
                        StringComparison.OrdinalIgnoreCase);
                Toolhead? matched = exactMatch
                    ? indexed
                    : FindLoadedMaterialToolhead(printer, req.MaterialType);
                if (matched is null)
                {
                    continue;
                }

                double? sourceUsable = TryGetUsableGrams(
                    coverageByToolheadId,
                    coverageByIndex,
                    matched,
                    req.MaterialType);
                List<FallbackGramsMember> fallbackMembers = [];

                // Only an exact-index source consumes its configured ordered fallback chain.
                if (exactMatch
                    && indexed is not null
                    && fallbacks.TryGetValue(
                        FilamentFallbackLookupKey.Create(printer.Id, indexed.Id, req.MaterialType),
                        out FilamentFallbackResolution? resolution))
                {
                    foreach (FilamentFallbackChainMember member in resolution.Members)
                    {
                        Toolhead? memberToolhead =
                            printer.Toolheads.FirstOrDefault(t => t.Id == member.ToolheadId);
                        if (memberToolhead is null
                            || !ToolheadIndexMapper.IsFilamentSource(
                                memberToolhead,
                                printer.Toolheads))
                        {
                            continue;
                        }

                        fallbackMembers.Add(new FallbackGramsMember(
                            memberToolhead.Id,
                            memberToolhead.Name,
                            TryGetUsableGrams(
                                coverageByToolheadId,
                                coverageByIndex,
                                memberToolhead,
                                req.MaterialType)));
                    }
                }

                contexts[(printer.Id, req.Tool)] =
                    new PerToolGramsContext(matched.Id, sourceUsable, fallbackMembers);
            }
        }

        return contexts;
    }

    private static double? TryGetUsableGrams(
        IReadOnlyDictionary<Guid, ToolheadCoverageDto> coverageByToolheadId,
        IReadOnlyDictionary<int, ToolheadCoverageDto> coverageByIndex,
        Toolhead toolhead,
        string requiredMaterial)
    {
        ToolheadCoverageDto? coverage = coverageByToolheadId.GetValueOrDefault(toolhead.Id)
            ?? coverageByIndex.GetValueOrDefault(toolhead.Index);
        if (coverage is null || string.IsNullOrWhiteSpace(coverage.Material))
        {
            return null;
        }

        if (!string.Equals(coverage.Material, requiredMaterial, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        return coverage.AvailableForNewDemandGrams;
    }

    private static Toolhead? MatchIndexedToolhead(Printer printer, int tool) =>
        printer.Toolheads
            .Where(t =>
                ToolheadIndexMapper.ToFilamentSourceGcodeToolIndex(
                    t,
                    printer.Toolheads) == tool)
            .OrderBy(t => t.Index)
            .FirstOrDefault();

    private static Toolhead? FindLoadedMaterialToolhead(Printer printer, string material) =>
        printer.Toolheads.FirstOrDefault(t =>
            ToolheadIndexMapper.IsFilamentSource(t, printer.Toolheads)
            && !string.IsNullOrWhiteSpace(t.CurrentMaterial)
            && string.Equals(t.CurrentMaterial, material, StringComparison.OrdinalIgnoreCase));

    private static FactorScore ScorePerToolLoadout(
        Printer printer,
        PrintJobToolMaterialRequirement req,
        bool gramsAware,
        PerToolGramsContext? gramsContext,
        Dictionary<Guid, double> gramsLedger)
    {
        string factorName = $"PerToolLoadout.T{req.Tool}";

        // When the slicer proved the tool is used but the material is unresolved, don't score
        // this tool — it stays neutral and non-hard.
        if (string.IsNullOrWhiteSpace(req.MaterialType))
        {
            return new FactorScore(factorName, 60, WeightPerToolLoadout, 60 * WeightPerToolLoadout, false);
        }

        // Stored MMU gate indices are one-based while G-code tools are zero-based. Prefer an
        // MMU source when a shared physical hotend maps to the same G-code tool.
        Toolhead? indexed = MatchIndexedToolhead(printer, req.Tool);
        if (indexed is not null
            && !string.IsNullOrWhiteSpace(indexed.CurrentMaterial)
            && string.Equals(indexed.CurrentMaterial, req.MaterialType, StringComparison.OrdinalIgnoreCase))
        {
            return ApplyGramsOverlay(
                factorName, 100, req, gramsAware, gramsContext, gramsLedger);
        }

        // Fall back: any physical toolhead or MMU gate currently loaded with the material.
        Toolhead? loadedElsewhere = FindLoadedMaterialToolhead(printer, req.MaterialType);
        if (loadedElsewhere is not null)
        {
            // A different-toolhead match is already partial credit, so it never consumes the
            // fallback-group path — only the proportional grams penalty applies here.
            return ApplyGramsOverlay(
                factorName, 75, req, gramsAware, gramsContext, gramsLedger);
        }

        // No toolhead has this material loaded — soft penalty, still non-hard so the operator
        // can decide to run a filament swap.
        string reason = indexed is null
            ? $"Tool T{req.Tool} not present on printer"
            : $"Tool T{req.Tool} loaded with '{indexed.CurrentMaterial ?? "(empty)"}', requires '{req.MaterialType}'";
        return new FactorScore(factorName, 20, WeightPerToolLoadout, 20 * WeightPerToolLoadout, false, reason);
    }

    /// <summary>
    /// Overlays #709 loaded-spool grams coverage onto a base per-tool material score (issue #711,
    /// F6, Finding 4). A slot short of the estimated grams is discounted proportionally, credited
    /// at a reduced weight when a configured fallback member covers the shortfall, or left at the
    /// material-only score with a "coverage unknown" note when grams cannot be verified.
    /// A printer-wide <paramref name="gramsLedger"/> tracks grams already committed to earlier
    /// requirements so a spool shared as a source or fallback member is never double-counted
    /// across the printer's requirement set (Finding H4).
    /// </summary>
    private static FactorScore ApplyGramsOverlay(
        string factorName,
        double baseScore,
        PrintJobToolMaterialRequirement req,
        bool gramsAware,
        PerToolGramsContext? gramsContext,
        Dictionary<Guid, double> gramsLedger)
    {
        double baseWeighted = baseScore * WeightPerToolLoadout;

        // No gram estimate or grams awareness disabled → preserve the legacy material-only score.
        if (!gramsAware || req.EstimatedGrams is not double estimated || estimated <= 0)
        {
            return new FactorScore(factorName, baseScore, WeightPerToolLoadout, baseWeighted, false);
        }

        // Coverage unknown for this printer, or this slot's remaining grams unavailable → keep the
        // material-only score but surface that grams could not be verified (Finding 4d).
        if (gramsContext?.SourceUsableGrams is not double sourceUsable)
        {
            return new FactorScore(
                factorName,
                baseScore,
                WeightPerToolLoadout,
                baseWeighted,
                false,
                $"T{req.Tool} coverage unknown (need {FormatGrams(estimated)}g)");
        }

        // Subtract grams already committed to earlier requirements from the shared source pool.
        double sourceUsableRemaining = sourceUsable;
        if (gramsContext.SourceToolheadId is Guid sourceId)
        {
            sourceUsableRemaining = Math.Max(0, sourceUsable - gramsLedger.GetValueOrDefault(sourceId));
        }

        double sourceConsumed = Math.Min(Math.Max(0, sourceUsableRemaining), estimated);
        if (gramsContext.SourceToolheadId is Guid chargedSourceId)
        {
            gramsLedger[chargedSourceId] =
                gramsLedger.GetValueOrDefault(chargedSourceId) + sourceConsumed;
        }

        double shortfallRemaining = estimated - sourceConsumed;
        if (shortfallRemaining <= 1e-6)
        {
            string sufficientCoverage =
                $"T{req.Tool} source usable {FormatGrams(sourceUsableRemaining)}g covers " +
                $"{FormatGrams(estimated)}g; shortfall remaining 0g; fallback closed gap: not needed";
            return new FactorScore(
                factorName,
                baseScore,
                WeightPerToolLoadout,
                baseWeighted,
                false,
                sufficientCoverage);
        }

        double fallbackConsumed = 0;
        List<string> memberDetails = [];
        foreach (FallbackGramsMember member in gramsContext.FallbackMembers)
        {
            if (member.UsableGrams is not double memberUsable)
            {
                memberDetails.Add($"{member.Name} usable unknown, consumed 0g");
                continue;
            }

            // Members are also shared pools — only their unallocated remainder is available.
            double memberUsableRemaining =
                Math.Max(0, memberUsable - gramsLedger.GetValueOrDefault(member.ToolheadId));
            double consumed = Math.Min(memberUsableRemaining, shortfallRemaining);
            fallbackConsumed += consumed;
            shortfallRemaining -= consumed;
            gramsLedger[member.ToolheadId] =
                gramsLedger.GetValueOrDefault(member.ToolheadId) + consumed;
            memberDetails.Add(
                $"{member.Name} usable {FormatGrams(memberUsableRemaining)}g, consumed {FormatGrams(consumed)}g");
            if (shortfallRemaining <= 1e-6)
            {
                shortfallRemaining = 0;
                break;
            }
        }

        double creditedRatio = Math.Clamp(
            (sourceConsumed + (fallbackConsumed * FallbackGramsDiscount)) / estimated,
            0,
            1);
        double reduced = Math.Round(baseScore * creditedRatio, 2);
        bool fallbackClosedGap = fallbackConsumed > 0 && shortfallRemaining <= 1e-6;
        string fallbackDetails = memberDetails.Count == 0
            ? "no usable configured fallback members"
            : string.Join("; ", memberDetails);
        string explanation =
            $"T{req.Tool} source usable {FormatGrams(sourceUsableRemaining)}g, consumed " +
            $"{FormatGrams(sourceConsumed)}g; {fallbackDetails}; shortfall remaining " +
            $"{FormatGrams(shortfallRemaining)}g; fallback closed gap: " +
            $"{(fallbackClosedGap ? "yes" : "no")}";
        if (shortfallRemaining > 1e-6)
        {
            explanation += "; insufficient usable coverage";
        }

        return new FactorScore(
            factorName,
            reduced,
            WeightPerToolLoadout,
            reduced * WeightPerToolLoadout,
            false,
            explanation);
    }

    private sealed record PerToolGramsContext(
        Guid? SourceToolheadId,
        double? SourceUsableGrams,
        IReadOnlyList<FallbackGramsMember> FallbackMembers);

    private sealed record FallbackGramsMember(Guid ToolheadId, string Name, double? UsableGrams);

    private static string FormatGrams(double grams) =>
        grams.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    private static FactorScore ScoreMaterialMatch(Printer printer, string? requiredMaterial, HashSet<string> clusterMateNames)
    {
        if (string.IsNullOrWhiteSpace(requiredMaterial))
        {
            return new FactorScore("MaterialMatch", 70, WeightMaterialMatch, 70 * WeightMaterialMatch, false);
        }

        // Check if printer's currently loaded material matches exactly
        if (!string.IsNullOrWhiteSpace(printer.CurrentMaterial)
            && string.Equals(printer.CurrentMaterial, requiredMaterial, StringComparison.OrdinalIgnoreCase))
        {
            return new FactorScore("MaterialMatch", 100, WeightMaterialMatch, 100 * WeightMaterialMatch, false);
        }

        // Check if printer's loaded material is a cluster mate (equivalent material)
        if (!string.IsNullOrWhiteSpace(printer.CurrentMaterial)
            && clusterMateNames.Count > 0
            && clusterMateNames.Contains(printer.CurrentMaterial))
        {
            return new FactorScore("MaterialMatch", 85, WeightMaterialMatch, 85 * WeightMaterialMatch, false);
        }

        if (printer.Toolheads.Any(t =>
            ToolheadIndexMapper.IsFilamentSource(t, printer.Toolheads) &&
            !string.IsNullOrWhiteSpace(t.CurrentMaterial) &&
            string.Equals(t.CurrentMaterial, requiredMaterial, StringComparison.OrdinalIgnoreCase)))
        {
            return new FactorScore("MaterialMatch", 100, WeightMaterialMatch, 100 * WeightMaterialMatch, false);
        }

        if (clusterMateNames.Count > 0 &&
            printer.Toolheads.Any(t =>
                ToolheadIndexMapper.IsFilamentSource(t, printer.Toolheads) &&
                !string.IsNullOrWhiteSpace(t.CurrentMaterial) &&
                clusterMateNames.Contains(t.CurrentMaterial)))
        {
            return new FactorScore("MaterialMatch", 85, WeightMaterialMatch, 85 * WeightMaterialMatch, false);
        }

        // Check toolhead supported materials
        bool anyToolheadSupports = printer.Toolheads.Any(t =>
            t.SupportedMaterials?.Any(m =>
                string.Equals(m, requiredMaterial, StringComparison.OrdinalIgnoreCase)) == true);

        if (anyToolheadSupports)
        {
            // Printer can handle the material but doesn't have it loaded
            return new FactorScore("MaterialMatch", 50, WeightMaterialMatch, 50 * WeightMaterialMatch, false);
        }

        // Check toolhead supported materials via cluster equivalence
        if (clusterMateNames.Count > 0)
        {
            bool anyToolheadSupportsCluster = printer.Toolheads.Any(t =>
                t.SupportedMaterials?.Any(m => clusterMateNames.Contains(m)) == true);

            if (anyToolheadSupportsCluster)
            {
                return new FactorScore("MaterialMatch", 45, WeightMaterialMatch, 45 * WeightMaterialMatch, false);
            }
        }

        // Check printer model's supported filament types
        bool modelSupports = printer.Model?.SupportedFilamentTypes.Any(f =>
            string.Equals(f.Name, requiredMaterial, StringComparison.OrdinalIgnoreCase)) == true;

        if (modelSupports)
        {
            return new FactorScore("MaterialMatch", 40, WeightMaterialMatch, 40 * WeightMaterialMatch, false);
        }

        // Check printer model's supported filament types via cluster equivalence
        if (clusterMateNames.Count > 0)
        {
            bool modelSupportsCluster = printer.Model?.SupportedFilamentTypes.Any(f =>
                clusterMateNames.Contains(f.Name)) == true;

            if (modelSupportsCluster)
            {
                return new FactorScore("MaterialMatch", 35, WeightMaterialMatch, 35 * WeightMaterialMatch, false);
            }
        }

        // No data about supported materials — don't eliminate, score low
        if (printer.Toolheads.All(t => t.SupportedMaterials is null or { Length: 0 })
            && (printer.Model?.SupportedFilamentTypes.Count ?? 0) == 0)
        {
            return new FactorScore("MaterialMatch", 30, WeightMaterialMatch, 30 * WeightMaterialMatch, false);
        }

        // Has material data but required material isn't in it
        return new FactorScore("MaterialMatch", 0, WeightMaterialMatch, 0, false,
            $"Printer does not support material '{requiredMaterial}'");
    }

    private static FactorScore ScoreNozzleDiameter(Printer printer, decimal? requiredDiameter)
    {
        if (!requiredDiameter.HasValue)
        {
            return new FactorScore("NozzleDiameter", 70, WeightNozzleDiameter, 70 * WeightNozzleDiameter, false);
        }

        double required = (double)requiredDiameter.Value;

        // Stored per-printer diameters are authoritative (NozzleModel only seeds them at creation)
        IReadOnlyList<double> diameters = printer.GetEffectiveNozzleDiameters();

        if (diameters.Any(diameter => Math.Abs(diameter - required) <= NozzleDiameterTolerance))
        {
            return new FactorScore("NozzleDiameter", 100, WeightNozzleDiameter, 100 * WeightNozzleDiameter, true);
        }

        // No stored nozzle data — score neutral
        if (diameters.Count == 0)
        {
            return new FactorScore("NozzleDiameter", 50, WeightNozzleDiameter, 50 * WeightNozzleDiameter, true);
        }

        // Has nozzle data but none match
        return new FactorScore("NozzleDiameter", 0, WeightNozzleDiameter, 0, true,
            $"No toolhead has nozzle diameter {required:F2}mm (±{NozzleDiameterTolerance}mm)");
    }

    private static FactorScore ScoreBuildVolume(Printer printer, GcodeFile? gcode)
    {
        // Build volume is a soft factor — no gcode size data means neutral score
        if (gcode is null)
        {
            return new FactorScore("BuildVolume", 70, WeightBuildVolume, 70 * WeightBuildVolume, false);
        }

        // We don't have per-gcode bounding box data yet, but we can compare against the
        // printer model that the gcode was sliced for vs this printer's build volume
        double? printerX = printer.MaxBuildVolumeX ?? printer.Model?.MaxX;
        double? printerY = printer.MaxBuildVolumeY ?? printer.Model?.MaxY;
        double? printerZ = printer.MaxBuildVolumeZ ?? printer.Model?.MaxZ;

        if (printerX is null || printerY is null || printerZ is null)
        {
            return new FactorScore("BuildVolume", 60, WeightBuildVolume, 60 * WeightBuildVolume, false);
        }

        // If the gcode was sliced for a specific model, and we know that model's volume,
        // check that this printer's volume is >= the target model's volume
        if (gcode.PrinterModel is not null)
        {
            double? gcodeX = gcode.PrinterModel.MaxX;
            double? gcodeY = gcode.PrinterModel.MaxY;
            double? gcodeZ = gcode.PrinterModel.MaxZ;

            if (gcodeX.HasValue && gcodeY.HasValue && gcodeZ.HasValue)
            {
                if (printerX >= gcodeX && printerY >= gcodeY && printerZ >= gcodeZ)
                {
                    return new FactorScore("BuildVolume", 100, WeightBuildVolume, 100 * WeightBuildVolume, false);
                }

                // Printer build volume is smaller — risky but not eliminated
                return new FactorScore("BuildVolume", 20, WeightBuildVolume, 20 * WeightBuildVolume, false);
            }
        }

        return new FactorScore("BuildVolume", 70, WeightBuildVolume, 70 * WeightBuildVolume, false);
    }

    private static FactorScore ScoreEnclosure(Printer printer, FilamentType? filament)
    {
        if (filament is null || !filament.NeedsEnclosure)
        {
            return new FactorScore("Enclosure", 100, WeightEnclosure, 100 * WeightEnclosure, false);
        }

        // Material needs enclosure — this is a hard requirement
        bool hasEnclosure = printer.HasEnclosure || (printer.Model?.HasEnclosure ?? false);
        if (hasEnclosure)
        {
            return new FactorScore("Enclosure", 100, WeightEnclosure, 100 * WeightEnclosure, false);
        }

        return new FactorScore("Enclosure", 0, WeightEnclosure, 0, false,
            $"Material '{filament.Name}' requires an enclosure but printer has none");
    }

    private static FactorScore ScoreNozzleHardness(Printer printer, FilamentType? filament)
    {
        if (filament is null || !filament.IsAbrasive)
        {
            return new FactorScore("NozzleHardness", 100, WeightNozzleHardness, 100 * WeightNozzleHardness, false);
        }

        // Material is abrasive — hardened nozzle is a hard requirement
        bool hasHardenedNozzle = printer.Toolheads.Any(t =>
            t.NozzleModel is not null && t.NozzleModel.IsHardened);

        if (hasHardenedNozzle)
        {
            return new FactorScore("NozzleHardness", 100, WeightNozzleHardness, 100 * WeightNozzleHardness, false);
        }

        // No nozzle data — can't confirm hardened, treat as unknown (don't eliminate)
        if (printer.Toolheads.All(t => t.NozzleModel is null))
        {
            return new FactorScore("NozzleHardness", 30, WeightNozzleHardness, 30 * WeightNozzleHardness, false);
        }

        return new FactorScore("NozzleHardness", 0, WeightNozzleHardness, 0, false,
            $"Material '{filament.Name}' is abrasive but no hardened nozzle found");
    }

    /// <summary>
    /// True when the G-code names a slice-target model that differs from a printer with a known
    /// model and no PrinterGroup assignment overrides the model check.
    /// </summary>
    internal static bool IsSlicedForDifferentModel(Printer printer, GcodeFile? gcode) =>
        gcode is { PrinterModelId: { } modelId, PrinterGroupId: null } &&
        printer.ModelId != Guid.Empty &&
        modelId != printer.ModelId;

    private static FactorScore ScoreModelMatch(Printer printer, GcodeFile? gcode)
    {
        if (gcode is null || gcode.PrinterModelId is null)
        {
            // No data — neutral score
            return new FactorScore("ModelMatch", 70, WeightModelMatch, 70 * WeightModelMatch, false);
        }

        // Hard failing factor so compatibility summaries agree with dispatch elimination.
        if (IsSlicedForDifferentModel(printer, gcode))
        {
            return new FactorScore("ModelMatch", 0, WeightModelMatch, 0, true,
                "G-code was sliced for a different printer model");
        }

        // Exact model match
        if (printer.ModelId == gcode.PrinterModelId)
        {
            return new FactorScore("ModelMatch", 100, WeightModelMatch, 100 * WeightModelMatch, false);
        }

        // Same manufacturer
        if (printer.Model is not null && gcode.PrinterModel is not null
            && printer.Model.ManufacturerId == gcode.PrinterModel.ManufacturerId)
        {
            return new FactorScore("ModelMatch", 50, WeightModelMatch, 50 * WeightModelMatch, false);
        }

        // Different manufacturer
        return new FactorScore("ModelMatch", 30, WeightModelMatch, 30 * WeightModelMatch, false);
    }

    private static FactorScore ScoreQueueDepth(int depth)
    {
        double score = depth switch
        {
            0 => 100,
            <= 2 => 70,
            <= 5 => 40,
            _ => 10,
        };
        return new FactorScore("QueueDepth", score, WeightQueueDepth, score * WeightQueueDepth, false);
    }

    private static FactorScore ScorePreferred(Guid printerId, Guid[]? preferred, Guid[]? excluded)
    {
        if (excluded is not null && excluded.Contains(printerId))
        {
            return new FactorScore("Preferred", 0, WeightPreferred, 0, true,
                "Printer is in the excluded list");
        }

        if (preferred is not null && preferred.Length > 0)
        {
            if (preferred.Contains(printerId))
            {
                return new FactorScore("Preferred", 100, WeightPreferred, 100 * WeightPreferred, false);
            }

            // Not in preferred list — lower score but don't eliminate
            return new FactorScore("Preferred", 30, WeightPreferred, 30 * WeightPreferred, false);
        }

        // No preference set — neutral
        return new FactorScore("Preferred", 70, WeightPreferred, 70 * WeightPreferred, false);
    }

    /// <summary>
    /// Hard elimination: if the G-code file specifies a PrinterGroupId, the candidate
    /// printer MUST be in that group. If no group is specified, all printers pass (backward compat).
    /// Weight is 0 — this is a gate, not a scoring factor.
    /// </summary>
    private static FactorScore ScorePrinterGroup(Printer printer, GcodeFile? gcode)
    {
        if (gcode?.PrinterGroupId is null)
        {
            // No group constraint — backward compatible, all printers pass
            return new FactorScore("PrinterGroup", 100, 0, 0, false);
        }

        if (printer.PrinterGroupId == gcode.PrinterGroupId)
        {
            return new FactorScore("PrinterGroup", 100, 0, 0, true);
        }

        // Printer is not in the required group — hard eliminate
        return new FactorScore("PrinterGroup", 0, 0, 0, true,
            $"G-code requires printer group '{gcode.PrinterGroupId}' but printer is in group '{printer.PrinterGroupId?.ToString() ?? "none"}'");
    }

    private FactorScore ScoreColorMatch(Printer printer, PrintJob job)
    {
        if (string.IsNullOrWhiteSpace(job.FilamentColor))
        {
            // Job doesn't specify a color — not a factor
            return new FactorScore("ColorMatch", 50, WeightColorMatch, 50 * WeightColorMatch, false);
        }

        string[] printerColors = printer.Toolheads
            .Where(t => ToolheadIndexMapper.IsFilamentSource(t, printer.Toolheads))
            .Select(t => t.CurrentFilamentColor)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!)
            .ToArray();

        if (printerColors.Length == 0)
        {
            // Printer has no color data — neutral
            logger.LogDebug("Dispatch color: printer {PrinterName} has no loaded color data", printer.Name);
            return new FactorScore("ColorMatch", 50, WeightColorMatch, 50 * WeightColorMatch, false);
        }

        // Exact hex match (case-insensitive, normalize # prefix)
        string jobHex = job.FilamentColor.Trim().TrimStart('#').ToUpperInvariant();
        if (printerColors.Any(c => string.Equals(jobHex, c.Trim().TrimStart('#').ToUpperInvariant(), StringComparison.Ordinal)))
        {
            logger.LogDebug(
                "Dispatch color: exact hex match for printer {PrinterName} (#{Hex})",
                printer.Name, jobHex);
            return new FactorScore("ColorMatch", 100, WeightColorMatch, 100 * WeightColorMatch, false);
        }

        // Compare color families
        (string Name, string Hex)? jobFamily = AutoTagService.HexToColorFamily(job.FilamentColor);
        if (jobFamily is null)
        {
            // Can't parse color — neutral
            return new FactorScore("ColorMatch", 50, WeightColorMatch, 50 * WeightColorMatch, false);
        }

        (string Name, string Hex)? matchingFamily = printerColors
            .Select(AutoTagService.HexToColorFamily)
            .FirstOrDefault(f => f is not null &&
                string.Equals(f.Value.Name, jobFamily.Value.Name, StringComparison.OrdinalIgnoreCase));
        if (matchingFamily is not null)
        {
            logger.LogDebug(
                "Dispatch color: same family '{Family}' for printer {PrinterName} (job #{JobHex})",
                jobFamily.Value.Name, printer.Name, jobHex);
            return new FactorScore("ColorMatch", 80, WeightColorMatch, 80 * WeightColorMatch, false);
        }

        // Different color family — slight penalty, don't eliminate
        logger.LogDebug(
            "Dispatch color: family mismatch for printer {PrinterName} (job {JobFamily})",
            printer.Name, jobFamily.Value.Name);
        return new FactorScore("ColorMatch", 20, WeightColorMatch, 20 * WeightColorMatch, false);
    }

    /// <summary>
    /// Returns the names of all filament types that share a material cluster with the given name.
    /// Used to score cluster-equivalent materials as a fallback when no exact match exists.
    /// </summary>
    private async Task<HashSet<string>> GetClusterMateNamesAsync(string filamentTypeName, CancellationToken ct)
    {
        List<Guid> clusterIds = await db.MaterialClusterMembers
            .Include(m => m.FilamentType)
            .Where(m => m.FilamentType.Name == filamentTypeName)
            .Select(m => m.ClusterId)
            .Distinct()
            .ToListAsync(ct);

        if (clusterIds.Count == 0)
        {
            return [];
        }

        List<string> names = await db.MaterialClusterMembers
            .Include(m => m.FilamentType)
            .Where(m => clusterIds.Contains(m.ClusterId))
            .Select(m => m.FilamentType.Name)
            .Distinct()
            .ToListAsync(ct);

        return new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
    }
}
