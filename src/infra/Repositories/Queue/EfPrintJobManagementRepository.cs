using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Queue;
using Microsoft.EntityFrameworkCore;

namespace Farm.Infrastructure.Repositories.Queue;

/// <summary>
/// EF Core implementation of print job management repository.
/// </summary>
public class EfPrintJobManagementRepository(AppDbContext context, TimeProvider? timeProvider = null) : IPrintJobManagementRepository
{
    private readonly AppDbContext _context = context ?? throw new ArgumentNullException(nameof(context));
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    // ============= BASIC CRUD OPERATIONS =============
    public async Task<PrintJob?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        return await _context.PrintJobs.FindAsync([id], ct);
    }

    public async Task<PrintJob?> GetByIdWithRelationsAsync(Guid id, CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .Include(pj => pj.GcodeFile)
            .Include(pj => pj.AssignedPrinter)
                .ThenInclude(p => p!.Model)
            .Include(pj => pj.ToolheadUsages)
            .FirstOrDefaultAsync(pj => pj.Id == id, ct);
    }

    public async Task<PrintJob?> GetByIdWithGcodeFileAsync(Guid id, CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .AsNoTracking()
            .Include(pj => pj.GcodeFile)
            .Include(pj => pj.AssignedPrinter)
                .ThenInclude(p => p!.Model)
            .Include(pj => pj.ToolheadUsages)
            .FirstOrDefaultAsync(pj => pj.Id == id, ct);
    }

    public async Task<PrintJob> AddAsync(PrintJob job, CancellationToken ct = default)
    {
        _ = await _context.PrintJobs.AddAsync(job, ct);
        _ = await _context.SaveChangesAsync(ct);
        return job;
    }

    public void Add(PrintJob job)
    {
        _context.PrintJobs.Add(job);
    }

    public async Task AddWithoutSaveAsync(PrintJob job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        _ = await _context.PrintJobs.AddAsync(job, ct);
    }

    public void AddDispatchLog(DispatchLog log)
    {
        ArgumentNullException.ThrowIfNull(log);
        _ = _context.DispatchLogs.Add(log);
    }

    public void Remove(PrintJob job)
    {
        _context.PrintJobs.Remove(job);
    }

    public async Task<PrintJob> UpdateAsync(PrintJob job, CancellationToken ct = default)
    {
        _ = _context.PrintJobs.Update(job);
        _ = await _context.SaveChangesAsync(ct);
        return job;
    }

    public async Task<bool> DeleteAsync(Guid id, CancellationToken ct = default)
    {
        PrintJob? job = await _context.PrintJobs.FindAsync([id], ct);
        if (job == null)
        {
            return false;
        }

        _ = _context.PrintJobs.Remove(job);
        _ = await _context.SaveChangesAsync(ct);
        return true;
    }

    public Task SaveChangesAsync(CancellationToken ct = default) => _context.SaveChangesAsync(ct);

    public void ClearTrackedChanges()
    {
        _context.ChangeTracker.Clear();
    }

    // ============= FILTERED QUERIES =============
    public async Task<List<PrintJob>> GetFilteredJobsAsync(
        PrintJobStatus? filterStatus = null,
        string? filterModel = null,
        string? filterMaterial = null,
        DateTime? deadlineStartUtc = null,
        DateTime? deadlineEndUtc = null,
        string sortBy = "priority",
        int limit = 100,
        int offset = 0,
        DateTime? queuedFrom = null,
        DateTime? queuedTo = null,
        CancellationToken ct = default)
    {
        IQueryable<PrintJob> query = _context.PrintJobs
            .AsNoTracking()
            .Include(pj => pj.GcodeFile)
            .Include(pj => pj.AssignedPrinter)
                .ThenInclude(p => p!.Model)
            .Include(pj => pj.ToolheadUsages)
            .AsQueryable();

        // Apply status filter or default to active jobs
        if (filterStatus.HasValue)
        {
            query = query.Where(pj => pj.Status == filterStatus.Value);
        }
        else
        {
            // Include all "active" statuses in default view:
            // - Queued: waiting in queue
            // - Assigned: assigned to printer but not yet started
            // - Printer-occupying: starting, printing, or paused
            query = query.Where(pj =>
                pj.Status == PrintJobStatus.Queued ||
                pj.Status == PrintJobStatus.Assigned ||
                PrintJobOccupancy.Statuses.Contains(pj.Status));
        }

        // Filter by printer model
        if (!string.IsNullOrEmpty(filterModel))
        {
            query = query.Where(pj => pj.AssignedPrinter != null &&
                pj.AssignedPrinter.Model != null &&
                pj.AssignedPrinter.Model.Name.Contains(filterModel));
        }

        // Filter by material
        if (!string.IsNullOrEmpty(filterMaterial))
        {
            query = query.Where(pj => (pj.RequiredMaterialType != null &&
                pj.RequiredMaterialType.Contains(filterMaterial)) ||
                (pj.GcodeFile != null && pj.GcodeFile.RequiredMaterial != null &&
                pj.GcodeFile.RequiredMaterial.Contains(filterMaterial)));
        }

        if (deadlineStartUtc.HasValue)
        {
            query = query.Where(pj => pj.DeadlineAtUtc.HasValue && pj.DeadlineAtUtc.Value >= deadlineStartUtc.Value);
        }

        if (deadlineEndUtc.HasValue)
        {
            query = query.Where(pj => pj.DeadlineAtUtc.HasValue && pj.DeadlineAtUtc.Value <= deadlineEndUtc.Value);
        }

        if (queuedFrom.HasValue)
        {
            query = query.Where(pj => pj.QueuedAt >= queuedFrom.Value);
        }

        if (queuedTo.HasValue)
        {
            query = query.Where(pj => pj.QueuedAt <= queuedTo.Value);
        }

        query = sortBy.ToLowerInvariant() switch
        {
            "queue" => query.OrderGroupedByScope(),
            "deadline" => query
                .OrderBy(pj => pj.DeadlineAtUtc.HasValue ? 0 : 1)
                .ThenBy(pj => pj.DeadlineAtUtc)
                .ThenByDescending(pj => pj.Priority)
                .ThenBy(pj => pj.QueuePosition),
            "deadline_desc" => query
                .OrderBy(pj => pj.DeadlineAtUtc.HasValue ? 0 : 1)
                .ThenByDescending(pj => pj.DeadlineAtUtc)
                .ThenByDescending(pj => pj.Priority)
                .ThenBy(pj => pj.QueuePosition),
            _ => query.OrderByPriorityDescending()
        };

        return await query
            .Skip(offset)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<List<PrintJob>> GetJobsByPrinterAsync(Guid printerId, int limit = 50, CancellationToken ct = default)
    {
        IQueryable<PrintJob> printerJobs = _context.PrintJobs
            .AsNoTracking()
            .Include(pj => pj.GcodeFile)
            .Include(pj => pj.AssignedPrinter)
                .ThenInclude(p => p!.Model)
            .Where(pj => pj.AssignedPrinterId == printerId);

        List<PrintJob> occupyingJobs = await printerJobs
            .WhereOccupiesPrinter()
            .OrderByPriorityDescending()
            .Take(limit)
            .ToListAsync(ct);
        int remainingLimit = limit - occupyingJobs.Count;
        if (remainingLimit <= 0)
        {
            return occupyingJobs;
        }

        List<PrintJob> assignedJobs = await printerJobs
            .Where(pj => pj.Status == PrintJobStatus.Assigned)
            .OrderByPriorityDescending()
            .Take(remainingLimit)
            .ToListAsync(ct);
        remainingLimit -= assignedJobs.Count;
        if (remainingLimit <= 0)
        {
            return [.. occupyingJobs, .. assignedJobs];
        }

        List<PrintJob> queuedJobs = await printerJobs
            .Where(pj => pj.Status == PrintJobStatus.Queued)
            .OrderWithinScope()
            .Take(remainingLimit)
            .ToListAsync(ct);
        return [.. occupyingJobs, .. assignedJobs, .. queuedJobs];
    }

    /// <summary>
    /// Lightweight projection of an active (Queued/Printing) job used only to compute per-printer
    /// queue summaries. Deliberately excludes GcodeFile/AssignedPrinter navigations — those are
    /// exactly what <see cref="GetPrinterQueueSummariesAsync"/> must avoid transferring.
    /// </summary>
    private sealed record ActiveQueueRow(
        Guid PrinterId,
        PrintJobStatus Status,
        int Priority,
        DateTime QueuedAt,
        Guid JobId);

    public async Task<List<PrinterQueueSummary>> GetPrinterQueueSummariesAsync(CancellationToken ct = default)
    {
        // Single flat query for every active job in the fleet - no Include, no per-printer
        // round trips. The result set is bounded by "jobs currently Queued or Printing",
        // never the full PrintJobs table.
        List<ActiveQueueRow> activeJobs = await _context.PrintJobs
            .Where(pj => pj.AssignedPrinterId != null &&
                (pj.Status == PrintJobStatus.Queued || pj.Status == PrintJobStatus.Printing))
            .Select(pj => new ActiveQueueRow(
                pj.AssignedPrinterId!.Value,
                pj.Status,
                pj.Priority,
                pj.QueuedAt,
                pj.Id))
            .ToListAsync(ct);

        return activeJobs
            .GroupBy(row => row.PrinterId)
            .Select(group =>
            {
                // Same deterministic order as QueueOrdering.OrderByPriorityDescending:
                // priority desc, then queued time, then job ID as the tiebreak.
                List<ActiveQueueRow> ordered = group
                    .OrderByDescending(row => row.Priority)
                    .ThenBy(row => row.QueuedAt)
                    .ThenBy(row => row.JobId)
                    .ToList();
                int printingIndex = ordered.FindIndex(row => row.Status == PrintJobStatus.Printing);
                return new PrinterQueueSummary(
                    group.Key,
                    ordered.Count(row => row.Status == PrintJobStatus.Queued),
                    ordered.Count(row => row.Status == PrintJobStatus.Printing),
                    printingIndex >= 0 ? printingIndex + 1 : null);
            })
            .ToList();
    }

    public async Task<List<PrintJob>> GetJobsByStatusAsync(PrintJobStatus status, CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .Where(pj => pj.Status == status)
            .ToListAsync(ct);
    }

    public async Task<List<PrintJob>> GetJobsByStatusesAsync(IEnumerable<PrintJobStatus> statuses, CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .Where(pj => statuses.Contains(pj.Status))
            .ToListAsync(ct);
    }

    // ============= STATISTICS & ANALYTICS =============
    public async Task<(int queued, int printing, int paused, int completed, int failed)> GetQueueStatsAsync(CancellationToken ct = default)
    {
        QueueStatsAggregate? counts = await BuildQueueStatsQuery(_context.PrintJobs)
            .SingleOrDefaultAsync(ct);

        if (counts is null)
        {
            return (queued: 0, printing: 0, paused: 0, completed: 0, failed: 0);
        }

        return (
            counts.Queued,
            counts.Printing,
            counts.Paused,
            counts.Completed,
            counts.Failed);
    }

    internal static IQueryable<QueueStatsAggregate> BuildQueueStatsQuery(IQueryable<PrintJob> jobs)
    {
        return jobs
            .Where(j => j.Status == PrintJobStatus.Queued
                     || j.Status == PrintJobStatus.Assigned
                     || j.Status == PrintJobStatus.Printing
                     || j.Status == PrintJobStatus.Paused
                     || j.Status == PrintJobStatus.Completed
                     || j.Status == PrintJobStatus.Failed)
            .GroupBy(j => j.Id != Guid.Empty)
            .Select(g => new QueueStatsAggregate(
                g.Count(j => j.Status == PrintJobStatus.Queued || j.Status == PrintJobStatus.Assigned),
                g.Count(j => j.Status == PrintJobStatus.Printing),
                g.Count(j => j.Status == PrintJobStatus.Paused),
                g.Count(j => j.Status == PrintJobStatus.Completed),
                g.Count(j => j.Status == PrintJobStatus.Failed)));
    }

    public async Task<double> GetAverageWaitTimeMinutesAsync(Guid? printerModelId = null, int lookbackDays = 30, CancellationToken ct = default)
    {
        DateTime cutoff = _timeProvider.GetUtcNow().UtcDateTime.AddDays(-lookbackDays);

        double totalWaitMinutes = 0;
        int count = 0;
        await foreach (WaitTimeInput job in BuildAverageWaitTimeQuery(_context.PrintJobs, cutoff, printerModelId)
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            totalWaitMinutes += Math.Max(0.0, (job.ActualStartTime!.Value - job.QueuedAt).TotalMinutes);
            count++;
        }

        return count == 0 ? 0 : totalWaitMinutes / count;
    }

    internal static IQueryable<WaitTimeInput> BuildAverageWaitTimeQuery(
        IQueryable<PrintJob> jobs, DateTime cutoff, Guid? printerModelId)
    {
        IQueryable<PrintJob> query = jobs.AsNoTracking()
            .Where(j => j.Status == PrintJobStatus.Completed
                     && j.ActualStartTime != null
                     && j.QueuedAt >= cutoff);

        if (printerModelId.HasValue)
        {
            query = query
                .Where(j => j.AssignedPrinter != null && j.AssignedPrinter.ModelId == printerModelId.Value);
        }

        return query.Select(j => new WaitTimeInput(j.QueuedAt, j.ActualStartTime));
    }

    internal sealed record WaitTimeInput(DateTime QueuedAt, DateTime? ActualStartTime);

    internal sealed record QueueStatsAggregate(
        int Queued,
        int Printing,
        int Paused,
        int Completed,
        int Failed);

    public async Task<List<PrinterModelQueueStats>> GetModelStatsAsync(CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .Include(pj => pj.AssignedPrinter)
                .ThenInclude(p => p!.Model)
            .Where(pj => pj.AssignedPrinter != null && pj.AssignedPrinter.Model != null)
            .GroupBy(pj => pj.AssignedPrinter!.Model!.Name)
            .Select(g => new PrinterModelQueueStats(
                g.Key,
                g.Count(j => j.Status == PrintJobStatus.Queued || j.Status == PrintJobStatus.Assigned),
                g.Count(j => j.Status == PrintJobStatus.Printing),
                g.Where(j => j.Status == PrintJobStatus.Queued || j.Status == PrintJobStatus.Assigned).Min(j => (DateTime?)j.QueuedAt)))
            .ToListAsync(ct);
    }

    public async Task<(List<PrintJob> jobs, int totalCount, int completedCount, int failedCount, int cancelledCount, long totalPrintTimeSeconds)> GetHistoryAsync(
        int limit = 50,
        int offset = 0,
        string sortBy = "completedAt",
        List<string>? statuses = null,
        DateTime? dateStart = null,
        DateTime? dateEnd = null,
        DateTime? deadlineStartUtc = null,
        DateTime? deadlineEndUtc = null,
        Func<IReadOnlyCollection<Guid>, CancellationToken, Task<IReadOnlySet<Guid>>>? filterVisibleJobIds = null,
        CancellationToken ct = default)
    {
        // Keep visibility, counts, and page rows consistent if a job's scope changes during the read.
        await using ProviderSafeSerializableTransactionScope? transaction = filterVisibleJobIds is null
            ? null
            : await ProviderSafeSerializableTransaction.BeginAsync(_context, ct);

        IQueryable<PrintJob> query = _context.PrintJobs
            .AsNoTracking()
            .Include(pj => pj.GcodeFile)
            .Include(pj => pj.AssignedPrinter)
                .ThenInclude(p => p!.Model)
            .Include(pj => pj.ToolheadUsages)
            .Include(pj => pj.Tags);

        // Filter by statuses - default to completed/failed/cancelled if not specified
        if (statuses != null && statuses.Count > 0)
        {
            List<PrintJobStatus> statusEnums = statuses
                .Select(s => Enum.TryParse<PrintJobStatus>(s, ignoreCase: true, out var status) ? status : (PrintJobStatus?)null)
                .Where(s => s.HasValue)
                .Select(s => s!.Value)
                .ToList();

            if (statusEnums.Count > 0)
            {
                query = query.Where(pj => statusEnums.Contains(pj.Status));
            }
        }
        else
        {
            // Default: show completed, failed, and cancelled jobs
            query = query.Where(pj => pj.Status == PrintJobStatus.Completed ||
                                      pj.Status == PrintJobStatus.Failed ||
                                      pj.Status == PrintJobStatus.Cancelled);
        }

        // Filter by date range (use ActualEndTime for completed/failed, QueuedAt for cancelled)
        if (dateStart.HasValue)
        {
            query = query.Where(pj => (pj.ActualEndTime ?? pj.QueuedAt) >= dateStart.Value);
        }

        if (dateEnd.HasValue)
        {
            query = query.Where(pj => (pj.ActualEndTime ?? pj.QueuedAt) <= dateEnd.Value);
        }

        if (deadlineStartUtc.HasValue)
        {
            query = query.Where(pj => pj.DeadlineAtUtc.HasValue && pj.DeadlineAtUtc.Value >= deadlineStartUtc.Value);
        }

        if (deadlineEndUtc.HasValue)
        {
            query = query.Where(pj => pj.DeadlineAtUtc.HasValue && pj.DeadlineAtUtc.Value <= deadlineEndUtc.Value);
        }

        if (filterVisibleJobIds is not null)
        {
            List<Guid> candidateIds = await query.Select(pj => pj.Id).ToListAsync(ct);
            IReadOnlySet<Guid> visibleIds = await filterVisibleJobIds(candidateIds, ct);
            if (visibleIds.Count == 0)
            {
                return ([], 0, 0, 0, 0, 0L);
            }

            Guid[] visibleJobIds = visibleIds.ToArray();
            query = query.Where(pj => EF.Parameter(visibleJobIds).Contains(pj.Id));
        }

        // Calculate statistics for the entire filtered result set (before pagination)
        int totalCount = await query.CountAsync(ct);
        int completedCount = await query.CountAsync(pj => pj.Status == PrintJobStatus.Completed, ct);
        int failedCount = await query.CountAsync(pj => pj.Status == PrintJobStatus.Failed, ct);
        int cancelledCount = await query.CountAsync(pj => pj.Status == PrintJobStatus.Cancelled, ct);

        // Sum total print time (in seconds) for jobs with ActualPrintTime
        // Note: We fetch the values and sum client-side to avoid EF Core translation issues with TimeSpan
        List<TimeSpan> printTimes = await query
            .Where(pj => pj.ActualPrintTime.HasValue)
            .Select(pj => pj.ActualPrintTime!.Value)
            .ToListAsync(ct);
        long totalPrintTimeSeconds = printTimes.Sum(t => (long)t.TotalSeconds);

        string mode = sortBy.ToLowerInvariant();
        IOrderedQueryable<PrintJob> ordered = mode switch
        {
            "duration" => query.OrderByDescending(pj => pj.ActualPrintTime ?? TimeSpan.Zero),
            "duration_asc" => query.OrderBy(pj => pj.ActualPrintTime ?? TimeSpan.Zero),
            "name" => query.OrderBy(pj => pj.GcodeFile != null ? pj.GcodeFile.Name : pj.Name),
            "name_desc" => query.OrderByDescending(pj => pj.GcodeFile != null ? pj.GcodeFile.Name : pj.Name),
            "status" => query.OrderBy(pj => pj.Status),
            "status_desc" => query.OrderByDescending(pj => pj.Status),
            "printer" => query.OrderBy(pj => pj.AssignedPrinter != null ? pj.AssignedPrinter.Name : "Unassigned"),
            "printer_desc" => query.OrderByDescending(pj => pj.AssignedPrinter != null ? pj.AssignedPrinter.Name : "Unassigned"),
            "model" => query.OrderBy(pj => pj.AssignedPrinter == null || pj.AssignedPrinter.Model == null)
                .ThenBy(pj => pj.AssignedPrinter != null && pj.AssignedPrinter.Model != null ? pj.AssignedPrinter.Model.Name : null),
            "model_desc" => query.OrderBy(pj => pj.AssignedPrinter == null || pj.AssignedPrinter.Model == null)
                .ThenByDescending(pj => pj.AssignedPrinter != null && pj.AssignedPrinter.Model != null ? pj.AssignedPrinter.Model.Name : null),
            "material" => query.OrderBy(pj => (pj.RequiredMaterialType ?? (pj.GcodeFile != null ? pj.GcodeFile.RequiredMaterial : null)) == null)
                .ThenBy(pj => pj.RequiredMaterialType ?? (pj.GcodeFile != null ? pj.GcodeFile.RequiredMaterial : null)),
            "material_desc" => query.OrderBy(pj => (pj.RequiredMaterialType ?? (pj.GcodeFile != null ? pj.GcodeFile.RequiredMaterial : null)) == null)
                .ThenByDescending(pj => pj.RequiredMaterialType ?? (pj.GcodeFile != null ? pj.GcodeFile.RequiredMaterial : null)),
            "oldest" => query.OrderBy(pj => pj.ActualEndTime ?? pj.QueuedAt),
            "deadline" => query.OrderBy(pj => pj.DeadlineAtUtc.HasValue ? 0 : 1).ThenBy(pj => pj.DeadlineAtUtc),
            "deadline_desc" => query.OrderBy(pj => pj.DeadlineAtUtc.HasValue ? 0 : 1).ThenByDescending(pj => pj.DeadlineAtUtc),
            _ => query.OrderByDescending(pj => pj.ActualEndTime ?? pj.QueuedAt)
        };

        List<PrintJob> jobs;
        if (mode is "filament" or "filament_desc" or "cost" or "cost_desc")
        {
            // Match the table's toolhead-first totals and actual/estimate fallback before paging.
            var values = query.Select(pj => new
            {
                Job = pj,
                Filament = pj.ToolheadUsages.Any()
                    ? pj.ToolheadUsages.Sum(tu => tu.FilamentUsageGrams ?? 0)
                    : pj.ActualFilamentUsage > 0 ? pj.ActualFilamentUsage.Value
                    : (pj.EstimatedFilamentUsage ?? (pj.GcodeFile != null ? pj.GcodeFile.EstimatedFilamentWeightG : null)) > 0
                        ? pj.EstimatedFilamentUsage ?? (pj.GcodeFile != null ? pj.GcodeFile.EstimatedFilamentWeightG : null)
                        : null,
                Cost = pj.ToolheadUsages.Any()
                    ? pj.ToolheadUsages.Sum(tu => (double)(tu.MaterialCostUsd ?? 0))
                    : (double)(pj.MaterialCostUsd ?? 0)
            });
            var sortedValues = mode switch
            {
                "filament" => values.OrderBy(value => value.Filament == null).ThenBy(value => value.Filament),
                "filament_desc" => values.OrderBy(value => value.Filament == null).ThenByDescending(value => value.Filament),
                "cost" => values.OrderBy(value => value.Cost <= 0).ThenBy(value => value.Cost),
                _ => values.OrderBy(value => value.Cost <= 0).ThenByDescending(value => value.Cost)
            };
            jobs = await sortedValues.ThenBy(value => value.Job.Id)
                .Skip(offset).Take(limit).Select(value => value.Job).ToListAsync(ct);
        }
        else
        {
            jobs = await ordered.ThenBy(pj => pj.Id).Skip(offset).Take(limit).ToListAsync(ct);
        }

        if (transaction is not null)
        {
            await transaction.CommitAsync(ct);
        }

        return (jobs, totalCount, completedCount, failedCount, cancelledCount, totalPrintTimeSeconds);
    }

    // ============= TIMELINE & HISTORY =============
    public async Task<List<PrintJobTimelineRow>> GetTimelineJobsAsync(
        DateTime? dateFrom = null,
        DateTime? dateTo = null,
        Guid? printerId = null,
        PrintJobStatus? filterStatus = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        return await BuildTimelineQuery(_context.PrintJobs, dateFrom, dateTo, printerId, filterStatus, limit)
            .ToListAsync(ct);
    }

    internal static IQueryable<PrintJobTimelineRow> BuildTimelineQuery(
        IQueryable<PrintJob> jobs,
        DateTime? dateFrom,
        DateTime? dateTo,
        Guid? printerId,
        PrintJobStatus? filterStatus,
        int limit)
    {
        IQueryable<PrintJob> query = jobs.AsNoTracking();

        if (dateFrom.HasValue)
        {
            query = query.Where(pj => pj.QueuedAt >= dateFrom.Value || pj.ActualStartTime >= dateFrom.Value);
        }

        if (dateTo.HasValue)
        {
            query = query.Where(pj => pj.QueuedAt <= dateTo.Value || pj.ActualEndTime <= dateTo.Value);
        }

        if (printerId.HasValue)
        {
            query = query.Where(pj => pj.AssignedPrinterId == printerId.Value);
        }

        if (filterStatus.HasValue)
        {
            query = query.Where(pj => pj.Status == filterStatus.Value);
        }

        return query
            .OrderByDescending(pj => pj.QueuedAt)
            .Take(limit)
            .Select(pj => new PrintJobTimelineRow(
                pj.Id,
                pj.Name,
                pj.GcodeFile != null ? pj.GcodeFile.Name : null,
                pj.AssignedPrinter != null ? pj.AssignedPrinter.Name : null,
                pj.Status,
                pj.CreatedAt,
                pj.ActualStartTime,
                pj.ActualEndTime,
                pj.ActualPrintTime,
                pj.EstimatedPrintTime));
    }

    public async Task<PrintJob?> GetJobWithStateHistoryAsync(Guid jobId, CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .AsNoTracking()
            .Include(pj => pj.GcodeFile)
            .Include(pj => pj.StateHistory)
            .FirstOrDefaultAsync(pj => pj.Id == jobId, ct);
    }

    public async Task<List<PrintJob>> GetCompletedJobsForAnalyticsAsync(
        Guid? printerId = null,
        DateTime? dateFrom = null,
        DateTime? dateTo = null,
        CancellationToken ct = default)
    {
        IQueryable<PrintJob> query = _context.PrintJobs
            .AsNoTracking()
            .Where(pj => pj.Status == PrintJobStatus.Completed && pj.ActualEndTime.HasValue);

        if (printerId.HasValue)
        {
            query = query.Where(pj => pj.AssignedPrinterId == printerId.Value);
        }

        if (dateFrom.HasValue)
        {
            query = query.Where(pj => pj.ActualEndTime >= dateFrom.Value);
        }

        if (dateTo.HasValue)
        {
            query = query.Where(pj => pj.ActualEndTime <= dateTo.Value);
        }

        return await query.ToListAsync(ct);
    }

    // ============= RELATED ENTITIES =============
    public async Task<GcodeFile?> GetGcodeFileAsync(Guid id, CancellationToken ct = default)
    {
        return await _context.GcodeFiles.FindAsync([id], ct);
    }

    public async Task<Printer?> GetPrinterWithModelAsync(Guid id, CancellationToken ct = default)
    {
        return await _context.Printers
            .Include(p => p.Model)
            .FirstOrDefaultAsync(p => p.Id == id, ct);
    }

    public async Task<List<Printer>> GetAvailablePrintersAsync(CancellationToken ct = default)
    {
        return await _context.Printers
            .Include(p => p.Model)
            .Include(p => p.Toolheads)
                .ThenInclude(t => t.NozzleModel)
                    .ThenInclude(n => n!.NozzleMaterial)
            .Where(p => p.IsAvailable)
            .ToListAsync(ct);
    }

    public async Task<int> GetNextQueuePositionAsync(Guid printerId, CancellationToken ct = default)
    {
        int? maxPosition = await _context.PrintJobs
            .Where(pj => pj.AssignedPrinterId == printerId && pj.Status == PrintJobStatus.Queued)
            .MaxAsync(pj => (int?)pj.QueuePosition, ct);

        return (maxPosition ?? 0) + 1;
    }

    // ============= BULK OPERATIONS =============
    public async Task<List<PrintJob>> GetByIdsAsync(IEnumerable<Guid> ids, CancellationToken ct = default)
    {
        List<Guid> idList = ids.ToList();
        return await _context.PrintJobs
            .Where(pj => idList.Contains(pj.Id))
            .ToListAsync(ct);
    }

    public async Task UpdateManyAsync(IEnumerable<PrintJob> jobs, CancellationToken ct = default)
    {
        _context.PrintJobs.UpdateRange(jobs);
        _ = await _context.SaveChangesAsync(ct);
    }

    // ============= HISTORY SEEDING OPERATIONS =============
    public async Task<List<Printer>> GetEnabledPrintersAsync(CancellationToken ct = default)
    {
        return await _context.Printers
            .AsNoTracking()
            .Include(p => p.ServiceState)
            .Where(p => p.IsEnabled)
            .ToListAsync(ct);
    }

    public async Task UpdatePrinterLastHistorySeedAsync(Guid printerId, DateTime lastSeedUtc, CancellationToken ct = default)
    {
        await _context.PrinterServiceStates
            .Where(s => s.PrinterId == printerId
                && (!s.LastHistorySeedUtc.HasValue || s.LastHistorySeedUtc < lastSeedUtc))
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(state => state.LastHistorySeedUtc, lastSeedUtc)
                    .SetProperty(state => state.Revision, state => state.Revision + 1),
                ct);
    }

    public async Task<bool> TryReplacePrinterLastHistorySeedAsync(
        Guid printerId, DateTime observedSeedUtc, DateTime replacementSeedUtc, CancellationToken ct = default)
    {
        return await _context.PrinterServiceStates
            .Where(state => state.PrinterId == printerId && state.LastHistorySeedUtc == observedSeedUtc)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(state => state.LastHistorySeedUtc, replacementSeedUtc)
                    .SetProperty(state => state.Revision, state => state.Revision + 1),
                ct) == 1;
    }

    public async Task<HashSet<string>> GetExternalJobIdsForPrinterAsync(Guid printerId, CancellationToken ct = default)
    {
        List<string> externalIds = await _context.PrintJobs
            .AsNoTracking()
            .Where(pj => pj.SourcePrinterId == printerId && pj.ExternalJobId != null)
            .Select(pj => pj.ExternalJobId!)
            .ToListAsync(ct);

        return externalIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<HashSet<string>> GetExternalJobIdsForPrinterAsync(
        Guid printerId, IReadOnlyCollection<string> candidateExternalJobIds, CancellationToken ct = default)
    {
        if (candidateExternalJobIds.Count == 0)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        // Normalize to upper-invariant so the SQL-translated comparison matches the caller's
        // case-insensitive semantics regardless of provider collation (SQLite/Postgres are
        // case-sensitive by default; SQL Server typically is not).
        HashSet<string> candidatesUpper = candidateExternalJobIds
            .Select(id => id.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);

        List<string> externalIds = await _context.PrintJobs
            .AsNoTracking()
            .Where(pj => pj.SourcePrinterId == printerId
                && pj.ExternalJobId != null
                && candidatesUpper.Contains(pj.ExternalJobId!.ToUpper()))
            .Select(pj => pj.ExternalJobId!)
            .ToListAsync(ct);

        return externalIds.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    public async Task<HashSet<DateTime>> GetActualStartTimesForPrinterAsync(Guid printerId, CancellationToken ct = default)
    {
        List<DateTime> rawStartTimes = await _context.PrintJobs
            .AsNoTracking()
            .Where(pj => (pj.SourcePrinterId == printerId || pj.AssignedPrinterId == printerId) && pj.ActualStartTime.HasValue)
            .Select(pj => pj.ActualStartTime!.Value)
            .ToListAsync(ct);

        return rawStartTimes
            .Select(startTime => startTime.AddTicks(-(startTime.Ticks % TimeSpan.TicksPerSecond)))
            .ToHashSet();
    }

    public async Task<HashSet<DateTime>> GetActualStartTimesForPrinterAsync(
        Guid printerId, IReadOnlyCollection<DateTime> candidateStartTimesUtc, CancellationToken ct = default)
    {
        if (candidateStartTimesUtc.Count == 0)
        {
            return new HashSet<DateTime>();
        }

        // Scope the query through the last tick of the latest candidate second,
        // rather than loading the printer's entire start-time history. The exact truncate-then-match
        // semantics below are preserved so this is behaviorally identical to the unbounded load for
        // any row within range, just cheaper to fetch.
        DateTime rangeStartUtc = candidateStartTimesUtc.Min();
        DateTime rangeEndUtc = ShiftHistoryTimeWithinBounds(candidateStartTimesUtc.Max(), TimeSpan.TicksPerSecond - 1);

        List<DateTime> rawStartTimes = await _context.PrintJobs
            .AsNoTracking()
            .Where(pj => (pj.SourcePrinterId == printerId || pj.AssignedPrinterId == printerId)
                && pj.ActualStartTime.HasValue
                && pj.ActualStartTime.Value >= rangeStartUtc
                && pj.ActualStartTime.Value <= rangeEndUtc)
            .Select(pj => pj.ActualStartTime!.Value)
            .ToListAsync(ct);

        HashSet<DateTime> candidateSeconds = candidateStartTimesUtc.ToHashSet();
        return rawStartTimes
            .Select(startTime => startTime.AddTicks(-(startTime.Ticks % TimeSpan.TicksPerSecond)))
            .Where(candidateSeconds.Contains)
            .ToHashSet();
    }

    public async Task<List<HistoryDuplicateCandidate>> GetHistoryDuplicateCandidatesAsync(CancellationToken ct = default)
    {
        // Post-epoch guard mirrors the harvest dedup: start-less jobs (epoch) are never duplicates.
        return await _context.PrintJobs
            .AsNoTracking()
            .Where(pj => pj.ActualStartTime.HasValue && pj.ActualStartTime.Value > DateTime.UnixEpoch)
            .Select(pj => new HistoryDuplicateCandidate(
                pj.Id,
                pj.SourcePrinterId,
                pj.AssignedPrinterId,
                pj.ActualStartTime!.Value,
                pj.WasSeededFromHistory,
                pj.IsExternalPrint,
                pj.ExternalJobId,
                pj.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task<PrintJob?> GetByExternalIdAsync(Guid printerId, string externalJobId, CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .FirstOrDefaultAsync(
                pj => pj.SourcePrinterId == printerId && pj.ExternalJobId == externalJobId,
                ct);
    }

    public async Task<PrintJob?> FindExistingJobForHistoryMatchAsync(
        Guid printerId,
        string filename,
        DateTime startTimeUtc,
        DateTime? endTimeUtc,
        CancellationToken ct = default)
    {
        if (startTimeUtc <= DateTime.UnixEpoch)
        {
            return null;
        }

        // Even an exact second can identify the wrong run when the provider clock is skewed.
        List<PrintJob> candidates = await BuildHistoryMatchQuery(printerId, filename, startTimeUtc, endTimeUtc)
            .Include(pj => pj.GcodeFile)
            .Take(2)
            .ToListAsync(ct);

        // EF returns a tracked entity linked earlier in this batch even though the stored row is unlinked.
        return candidates is [PrintJob { ExternalJobId: null, SourcePrinterId: null } candidate] ? candidate : null;
    }

    public async Task<bool> HasCompetingHistoryMatchesAsync(
        Guid printerId,
        string filename,
        DateTime startTimeUtc,
        DateTime? endTimeUtc,
        CancellationToken ct = default)
    {
        return startTimeUtc > DateTime.UnixEpoch
            && await BuildHistoryMatchQuery(printerId, filename, startTimeUtc, endTimeUtc).Take(2).CountAsync(ct) > 1;
    }

    private IQueryable<PrintJob> BuildHistoryMatchQuery(
        Guid printerId,
        string filename,
        DateTime startTimeUtc,
        DateTime? endTimeUtc)
    {
        string fileNameOnly = Path.GetFileName(filename);
        string fileStem = Path.GetFileNameWithoutExtension(filename);

        // Allow some clock drift and differences in how providers report start times.
        const long toleranceTicks = 15 * TimeSpan.TicksPerMinute;
        DateTime startMinUtc = ShiftHistoryTimeWithinBounds(startTimeUtc, -toleranceTicks);
        DateTime startMaxUtc = ShiftHistoryTimeWithinBounds(startTimeUtc, toleranceTicks);

        IQueryable<PrintJob> query = _context.PrintJobs
            .Where(pj => pj.AssignedPrinterId == printerId)

            // If ExternalJobId is already set, it will be deduped by GetExternalJobIdsForPrinterAsync.
            // We only want to match jobs that were created by PrintFarmer but not yet linked to a printer history ID.
            .Where(pj => pj.ExternalJobId == null && pj.SourcePrinterId == null)
            .Where(pj => !pj.WasSeededFromHistory)

            // Queue time does not establish that the job (for example, a rerun) ever printed.
            .Where(pj => pj.ActualStartTime > DateTime.UnixEpoch
                && pj.ActualStartTime >= startMinUtc && pj.ActualStartTime <= startMaxUtc)

            // A retired final copy retains its start for reporting, not for linking a later print.
            .Where(pj => !_context.JobStateHistories.Any(h => h.JobId == pj.Id && h.RetiredPrinterId != null &&
                h.ToState == nameof(PrintJobStatus.Completed)))
            .Where(pj =>
                pj.Name == fileNameOnly ||
                pj.Name == fileStem ||
                (pj.GcodeFile != null && (pj.GcodeFile.Name == fileNameOnly || pj.GcodeFile.FileName == fileNameOnly)));

        // If we have an end time, prefer a tighter match.
        if (endTimeUtc.HasValue)
        {
            DateTime endMinUtc = ShiftHistoryTimeWithinBounds(endTimeUtc.Value, -toleranceTicks);
            DateTime endMaxUtc = ShiftHistoryTimeWithinBounds(endTimeUtc.Value, toleranceTicks);
            query = query.Where(pj => (pj.ActualEndTime ?? pj.UpdatedAt) >= endMinUtc && (pj.ActualEndTime ?? pj.UpdatedAt) <= endMaxUtc);
        }

        return query;
    }

    private static DateTime ShiftHistoryTimeWithinBounds(DateTime timestamp, long ticks)
    {
        return new DateTime(Math.Clamp(timestamp.Ticks + ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), timestamp.Kind);
    }

    public async Task<GcodeFile?> FindGcodeFileByFilenameAsync(string filename, CancellationToken ct = default)
    {
        string name = Path.GetFileName(filename);
        return await _context.GcodeFiles
            .AsNoTracking()
            .FirstOrDefaultAsync(g => g.Name == name || g.FileName == name, ct);
    }

    public async Task<int> GetMaxQueuePositionAsync(CancellationToken ct = default)
    {
        return await _context.PrintJobs
            .Where(pj => pj.Status == PrintJobStatus.Queued || pj.Status == PrintJobStatus.Printing)
            .MaxAsync(pj => (int?)pj.QueuePosition, ct) ?? -1;
    }

    public async Task<List<Toolhead>> GetToolheadsForPrinterAsync(Guid printerId, CancellationToken ct = default)
    {
        return await _context.Toolheads
            .Where(t => t.PrinterId == printerId)
            .OrderBy(t => t.Index)
            .ToListAsync(ct);
    }

    public Task AddToolheadUsageAsync(PrintJobToolheadUsage usage, CancellationToken ct = default)
    {
        _context.Set<PrintJobToolheadUsage>().Add(usage);
        return Task.CompletedTask;
    }
}
