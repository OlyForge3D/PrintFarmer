// <copyright file="BackendControlCommandConsumerService.cs" company="PlaceholderCompany">
// SPDX-License-Identifier: AGPL-3.0-only
// </copyright>

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Farm.Infrastructure.Data;
using Farm.Infrastructure.Domain;
using Farm.Infrastructure.Services.Printers;
using Farm.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using BackendReconciliationOutcome = Farm.Infrastructure.Services.Queue.QueueReconciliationService.BackendReconciliationOutcome;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>
/// Executes durable cancel/abort hardware commands and applies their lifecycle transition
/// only after the backend confirms the idempotent cancel operation.
/// </summary>
public sealed class BackendControlCommandConsumerService(
    IServiceScopeFactory scopeFactory,
    ILogger<BackendControlCommandConsumerService> logger,
    TimeProvider? timeProvider = null,
    IOptions<BackendTimeoutSettings>? backendTimeoutSettings = null) : BackgroundService
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private readonly TimeSpan _probeTimeout =
        (backendTimeoutSettings?.Value ?? new BackendTimeoutSettings()).StatusPollTimeout;

    public const string EventType = "PrintFarmer.Queue.BackendControlCommand.v1";

    // Receipts can only be observed. They cannot be picked up by the hardware sender.
    public const string ObservationEventType = "PrintFarmer.Queue.OperatorControlObservation.v1";

    public const string HistoryObservationEventType = "PrintFarmer.Queue.EarlyHistoryObservation.v1";

    internal const string SupersededObservation = "observation_superseded";
    internal const string DirectControlInFlight = "direct_control_in_flight";

    // Every observation insert already takes this lock during sequence allocation,
    // before saving dispatch state. Join that order without allocating a sequence.
    internal static async Task LockObservationWritesAsync(AppDbContext db, CancellationToken ct)
    {
        if (db.Database.IsRelational())
        {
            await db.OutboxSequenceStates.Where(s => s.Id == 1)
                .ExecuteUpdateAsync(set => set.SetProperty(s => s.Revision, s => s.Revision), ct);
        }
    }

    // Serialize the final history check, registration and callback fallback for one printer.
    // Take this before any outbox allocation, never during a provider call.
    internal static async Task LockPrinterAsync(AppDbContext db, Guid printerId, CancellationToken ct)
    {
        if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.SqlServer")
        {
            // Keep a transaction-duration update lock on the clustered row. Unlike an
            // exclusive lock it allows a sequence-owning assignment to read IsEnabled.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT [Id] FROM [Printers] WITH (UPDLOCK, ROWLOCK, INDEX(1)) WHERE [Id] = {printerId}", ct);
        }
        else if (db.Database.IsRelational())
        {
            await db.Printers.Where(p => p.Id == printerId)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.Revision, p => p.Revision), ct);
        }
    }

    /// <summary>Capture completed reports with their owner before staging an import on any host.</summary>
    public static async Task<AbortHistoryProtection> ObserveHistoryPageAsync(
        AppDbContext db, Printer printer, IReadOnlyList<(string Id, long Start, string? CompletedFile)> history,
        IDbOutboxSequenceAllocator? allocator, DateTime now, CancellationToken ct)
    {
        var keys = history.Select(row => (row.Id, row.Start));
        if (allocator is null || !history.Any(row => row.CompletedFile is not null))
        {
            return await GetAbortHistoryProtectionAsync(db, printer, keys, ct);
        }

        bool fileOccurrences = printer.Backend == (int)PrinterBackend.OctoPrint;
        var initial = new AbortHistoryProtection { UsesFileOccurrences = fileOccurrences };
        await LoadOwnersAsync(db, printer, initial, ct);
        if (initial.UnlinkedRedispatchId is not Guid attemptId)
        {
            await LoadRetirementsAsync(db, printer, initial, keys, ct);
            return initial;
        }

        // Filter retired occurrences before bounding the candidates: two
        // remaining keys are ambiguous even if an earlier row was retired.
        var page = new AbortHistoryProtection { UsesFileOccurrences = fileOccurrences };
        await LoadRetirementsAsync(db, printer, page, keys, ct);

        // Serialize the first owner observation and its witnesses. Neither
        // provider I/O nor a large backfill query belongs inside this lock.
        await using var transaction = await QueueOutboxTransactionScope.BeginAsync(db, ct);
        await LockPrinterAsync(db, printer.Id, ct);
        await LoadOwnersAsync(db, printer, page, ct);
        if (page.UnlinkedRedispatchId != attemptId)
        {
            // A callback may have committed during the backfill read. Include its
            // UID in the final locked check even when timestamp dedupe stages no job.
            string? hint = await db.JobStateHistories.AsNoTracking()
                .Where(h => h.Id == attemptId && h.RetiredPrinterId == printer.Id &&
                    h.RetiredStartMin == null && h.RetiredStartMax == null)
                .Select(h => h.RetiredBackendJobId).SingleOrDefaultAsync(ct);
            if (hint is not null)
            {
                page.CreditsAwaitingStart.Add(hint);
            }
        }

        if (page.UnlinkedRedispatchId is not null &&
            await ControlPrinterSnapshot.ReadAsync(db, printer.Id, ct) is { } current &&
            current.Revision == printer.Revision &&
            current.EndpointHash == ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl))
        {
            foreach (var (id, start, file) in history)
            {
                if (file is not null && !page.Protects(id, start))
                {
                    page.DeferHistory(id, id, file, start, PrintJobStatus.Completed);
                }
            }

            if (page.DeferredOwner is { } owner)
            {
                // A retirement may have committed after the large read. Recheck
                // just these two keys, never promote a partial set to a match.
                await LoadRetirementsAsync(db, printer, page, page.EarlyReports.Select(r => (r.Id, r.Start)), ct);
                if (page.EarlyReports.Any(r => page.Protects(r.Id, r.Start)))
                {
                    throw new InvalidOperationException("History occurrence retired during observation; retry the page.");
                }

                if (await StageHistoryReportsAsync(db, page, owner, current.EndpointHash, allocator, now, ct))
                {
                    await db.SaveChangesAsync(ct);
                }
            }
        }

        await transaction.CommitAsync(ct);
        return page;
    }

    /// <summary>Keep imports from overwriting disconnected owners and pending or applied Aborts.</summary>
    public static async Task<AbortHistoryProtection> GetAbortHistoryProtectionAsync(
        AppDbContext db, Printer printer, IEnumerable<(string Id, long Start)> history, CancellationToken ct)
    {
        var protection = new AbortHistoryProtection { UsesFileOccurrences = printer.Backend == (int)PrinterBackend.OctoPrint };
        await LoadOwnersAsync(db, printer, protection, ct);
        await LoadRetirementsAsync(db, printer, protection, history, ct);
        return protection;
    }

    private static async Task LoadOwnersAsync(
        AppDbContext db, Printer printer, AbortHistoryProtection protection, CancellationToken ct)
    {
        Guid printerId = printer.Id;
        string endpoint = ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl);
        var pending = db.QueueDispatchOutbox.Where(c => c.PrinterId == printerId &&
            (c.EventType == ObservationEventType || c.EventType == EventType) &&
            (c.Status == QueueOutboxEventStatus.Processing ||
             c.FailureCode == "manual_control_reconciliation_required" ||
             (c.EventType == EventType && c.Status == QueueOutboxEventStatus.Pending) ||
             (c.EventType == ObservationEventType && c.FailureCode == SupersededObservation)));
        var owners = await (
            from state in db.PrinterDispatchStates.AsNoTracking()
            join attempt in db.QueueDispatchAttempts on state.ActiveDispatchAttemptId equals attempt.Id
            join job in db.PrintJobs on state.ActiveJobId equals job.Id
            join c in pending on new { AttemptId = state.ActiveDispatchAttemptId, AggregateId = job.Id }
                equals new { c.AttemptId, c.AggregateId } into controls
            from receipt in controls.DefaultIfEmpty()
            where state.PrinterId == printerId && attempt.PrinterId == printerId && attempt.PrintJobId == job.Id
            select new
            {
                Attempt = attempt,
                job.Id,
                job.Name,
                job.ActualStartTime,
                Redispatched = !job.IsExternalPrint && !job.WasSeededFromHistory &&
                    db.JobStateHistories.Any(h => h.JobId == job.Id && h.RetiredPrinterId != null),
                LinkedId = job.SourcePrinterId == printerId ? job.ExternalJobId : null,
                receipt.PayloadJson,
                receipt.FailureCode,
                Competing = attempt.BackendJobId != null && db.PrintJobs.Any(j => j.SourcePrinterId == printerId &&
                    j.ExternalJobId == attempt.BackendJobId && j.Id != attempt.PrintJobId),
            }).ToListAsync(ct);
        var source = new ControlPrinterSnapshot(printer.Name, printer.ConfigurationRevision, endpoint, printer.Revision);
        foreach (var owner in owners)
        {
            // An unsent command can be pruned. Protect the retained job and its current
            // import key, not an unlinked provider UID on a different printer.
            if (!source.MatchesTerminalSource(owner.Attempt))
            {
                protection.ProtectOwner(owner.Id, owner.LinkedId, owner.ActualStartTime);
                break;
            }

            if (owner.Redispatched)
            {
                protection.ProtectRedispatch(owner.Attempt, owner.LinkedId, owner.Name);
            }

            bool uncertainStart = owner.Attempt.Outcome is DispatchAttemptOutcome.Unknown or DispatchAttemptOutcome.InProgress;
            if (owner.PayloadJson is not null && (owner.FailureCode != SupersededObservation || uncertainStart) &&
                ReadAbort(owner.PayloadJson, owner.Attempt) is not null)
            {
                // The importer may have linked a native job even when Start returned no UID.
                protection.ProtectOwner(owner.Id, owner.LinkedId, owner.ActualStartTime);
                protection.ProtectPending(owner.Attempt, owner.Competing);
                break;
            }
        }
    }

    private static async Task LoadRetirementsAsync(
        AppDbContext db, Printer printer, AbortHistoryProtection protection, IEnumerable<(string Id, long Start)> history, CancellationToken ct)
    {
        Guid printerId = printer.Id;
        string endpoint = ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var startless = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, start) in history)
        {
            ids.UnionWith(protection.LookupIds(id, start));
            if (protection.UsesFileOccurrences && start <= 0)
            {
                startless.Add(id);
            }
        }

        var retired = db.JobStateHistories.AsNoTracking()
            .Where(h => h.RetiredPrinterId == printerId && h.RetiredBackendJobId != null)
            .Where(h => h.RetiredEndpointHash == endpoint ||
                (h.RetiredEndpointHash == null && h.RetiredLegacyPrinterRevision == printer.Revision));

        // Limit the number of SQL parameters even on a 10,000-entry initial backfill.
        foreach (string[] batch in ids.Chunk(1000))
        {
            var applied = await retired.Where(h => batch.Contains(h.RetiredBackendJobId!))
                .Select(h => new { h.RetiredBackendJobId, h.RetiredStartMin, h.RetiredStartMax })
                .ToListAsync(ct);
            foreach (var row in applied)
            {
                if (row.RetiredStartMin is long min && row.RetiredStartMax is long max)
                {
                    protection.ProtectApplied(row.RetiredBackendJobId!, min, max);
                }
                else if (row.RetiredStartMin is null && row.RetiredStartMax is null)
                {
                    protection.CreditsAwaitingStart.Add(row.RetiredBackendJobId!);
                }
            }
        }

        // A startless OctoPrint replay cannot build its own qualified key.
        // Compare the incoming names against the stored occurrence second.
        foreach (string[] batch in startless.Chunk(1000))
        {
            var aliases = await retired
                .Where(h => h.RetiredStartMin > 0 && h.RetiredStartMin == h.RetiredStartMax &&
                    batch.Any(name => h.RetiredBackendJobId == name + "@" + h.RetiredStartMin.Value.ToString()))
                .Select(h => new { Key = h.RetiredBackendJobId!, Start = h.RetiredStartMin!.Value })
                .ToListAsync(ct);
            foreach (var alias in aliases)
            {
                protection.ProtectStartlessAlias(alias.Key, alias.Start, startless);
            }
        }
    }

    /// <summary>Hold the registration lock through staged history changes and the watermark grant.</summary>
    public static async Task<(int Added, int Updated, bool PendingSkip, bool SourceChanged, bool Observed)> ExcludeConcurrentAbortsAsync(
        AppDbContext db, Printer printer, IReadOnlySet<string> skippedKnownIds, AbortHistoryProtection page,
        IDbOutboxSequenceAllocator? allocator, DateTime now, CancellationToken ct)
    {
        Guid printerId = printer.Id;
        await LockPrinterAsync(db, printerId, ct);
        var current = await ControlPrinterSnapshot.ReadAsync(db, printerId, ct);
        if (current is null || current.Revision != printer.Revision ||
            current.EndpointHash != ControlPrinterSnapshot.Fingerprint(printer.Backend, printer.BackendPort, printer.ServerUrl))
        {
            return (0, 0, false, true, false);
        }

        var changes = db.ChangeTracker.Entries<PrintJob>()
            .Where(e => e.State != EntityState.Unchanged && e.Entity.SourcePrinterId == printerId &&
                !string.IsNullOrWhiteSpace(e.Entity.ExternalJobId)).ToList();
        var checkIds = changes.Select(e => (
            page.ProviderId(e.Entity.ExternalJobId!), AbortHistoryProtection.UnixSecond(e.Entity.ActualStartTime ?? DateTime.UnixEpoch)));

        // A matching start second can deduplicate a completed report without
        // staging a job. Recheck its pending key before a later run can reuse it.
        var pendingReports = page.CreditReports.Where(r => r.Completed && page.CreditsAwaitingStart.Contains(r.Id))
            .Select(r => (r.Id, r.Start));
        var protection = await GetAbortHistoryProtectionAsync(db, printer, checkIds.Concat(pendingReports), ct);
        bool observed = protection.CreditsAwaitingStart.Count != 0 &&
            await AttachCreditedStartsAsync(db, printerId, current.EndpointHash, protection, page.CreditReports, ct);
        var protectedIds = changes.Where(e =>
                protection.Protects(e.Entity, page.ProviderId(e.Entity.ExternalJobId!), e.State == EntityState.Deleted))
            .Select(e => e.Entity.ExternalJobId!).ToHashSet(StringComparer.Ordinal);
        int added = 0;
        int updated = 0;
        foreach (var change in changes.Where(e => protectedIds.Contains(e.Entity.ExternalJobId!)))
        {
            // Duplicate repair stages a deletion alongside the update of the linked job.
            if (change.State == EntityState.Added)
            {
                added++;
            }
            else if (change.State == EntityState.Modified)
            {
                updated++;
            }

            change.State = EntityState.Detached;
        }

        if (page.ConfirmImportOwner(protection) is { } owner && allocator is not null)
        {
            observed |= await StageHistoryReportsAsync(db, page, owner, current.EndpointHash, allocator, now, ct);
        }
        else if (page.DeferredOwner is { } deferred && page.EarlyReports.Any(r => r.Completed))
        {
            // The callback won the printer lock between reading the page and
            // writing its witness. Only enrich that attempt's committed credit.
            var credit = await PendingCredits(db, printerId, current.EndpointHash)
                .SingleOrDefaultAsync(c => c.Attempt.Id == deferred.Id && c.Attempt.PrintJobId == deferred.PrintJobId, ct);
            if (credit is not null && await ConfirmEarlyReportAsync(
                    db, credit.Attempt, true, credit.Transition.TransitionedAtUtc.AddSeconds(2), ct, page.EarlyReports) is { } report)
            {
                report.Retire(credit.Transition);
                observed = true;
            }
        }

        bool pending = protection.HasPendingKey(skippedKnownIds) ||
            skippedKnownIds.Any(id => protection.IsPending(page.ProviderId(id), 0));
        return (added, updated, pending, false, observed);
    }

    private sealed class PendingCredit
    {
        public required JobStateHistory Transition { get; init; }

        public required QueueDispatchAttempt Attempt { get; init; }

        public required DateTime? NextClaimUtc { get; init; }
    }

    private static IQueryable<PendingCredit> PendingCredits(AppDbContext db, Guid printerId, string endpoint) =>
        from h in db.JobStateHistories
        join a in db.QueueDispatchAttempts on h.Id equals a.Id
        where h.JobId == a.PrintJobId && a.PrinterId == printerId && h.RetiredPrinterId == printerId &&
            h.RetiredEndpointHash == endpoint && a.PrinterEndpointHashAtClaim == endpoint &&
            h.RetiredStartMin == null && h.RetiredStartMax == null &&
            (h.RetiredBackendJobId == null || h.RetiredBackendJobId == a.BackendJobId) &&
            (h.ToState == nameof(PrintJobStatus.Queued) || h.ToState == nameof(PrintJobStatus.Completed))
        select new PendingCredit
        {
            Transition = h,
            Attempt = a,

            // Ad-hoc starts have no queue job. Even after reconciliation releases
            // the lease, a subsequent accepted run bounds the prior credit.
            NextClaimUtc = db.QueueDispatchAttempts
                .Where(next => next.PrinterId == printerId && next.Id != a.Id &&
                    ((next.Outcome == DispatchAttemptOutcome.Accepted && next.ClaimedAtUtc >= a.ClaimedAtUtc) ||
                     db.PrinterDispatchStates.Any(s => s.PrinterId == printerId && s.ActiveDispatchAttemptId == next.Id)))
                .Min(next => (DateTime?)next.ClaimedAtUtc),
        };

    // A callback can release the lease before the importer ever observes
    // its owner. Use the accepted UID on the credit, never a filename match.
    private static async Task<bool> AttachCreditedStartsAsync(
        AppDbContext db, Guid printerId, string endpoint, AbortHistoryProtection protection,
        HashSet<(string Id, long Start, bool Completed)> pageReports, CancellationToken ct)
    {
        var reports = pageReports.Where(r => protection.CreditsAwaitingStart.Contains(r.Id) && !protection.Protects(r.Id, r.Start))
            .Select(r => (r.Id, r.Start)).Distinct().ToLookup(r => r.Id, r => r.Start, StringComparer.Ordinal);

        bool attached = false;
        foreach (var batch in reports.Select(group => group.Key).Chunk(1000))
        {
            var credits = await PendingCredits(db, printerId, endpoint)
                .Where(c => batch.Contains(c.Transition.RetiredBackendJobId!)).ToListAsync(ct);
            var matches = credits.SelectMany(credit => reports[credit.Transition.RetiredBackendJobId!]
                .Where(start => start >= AbortHistoryProtection.UnixSecond(credit.Attempt.ClaimedAtUtc) &&
                    (credit.NextClaimUtc is not DateTime next || start < AbortHistoryProtection.UnixSecond(next)) &&
                    start <= AbortHistoryProtection.UnixSecond(credit.Transition.TransitionedAtUtc.AddSeconds(2)))
                .Select(start => (Credit: credit, Id: credit.Transition.RetiredBackendJobId!, Start: start))).ToList();
            var byOccurrence = matches.ToLookup(match => (match.Id, match.Start));
            foreach (var group in matches.GroupBy(match => match.Credit))
            {
                // The occurrence and the credit must each have exactly one counterpart.
                var (credit, id, start) = group.First();
                if (group.Skip(1).Any() || byOccurrence[(id, start)].Skip(1).Any() || id != credit.Attempt.BackendJobId)
                {
                    continue;
                }

                DateTime latest = credit.Transition.TransitionedAtUtc.AddSeconds(2);
                bool completed = pageReports.Contains((id, start, true));
                if (await ConfirmEarlyReportAsync(db, credit.Attempt, completed, latest, ct, [(id, start, completed)]) is not { } report)
                {
                    continue;
                }

                // Don't seed a stale active echo as a competing job. Suppress it
                // on this page only; only a completed report can bind the credit.
                protection.ProtectApplied(id, report.Start, report.Start);
                if (completed)
                {
                    report.Retire(credit.Transition);
                    attached = true;
                }
            }
        }

        return attached;
    }

    // Save import evidence only. Never change a Starting job, dispatch attempt or provider UID.
    private static async Task<bool> StageHistoryReportsAsync(
        AppDbContext db, AbortHistoryProtection page, QueueDispatchAttempt owner, string endpoint,
        IDbOutboxSequenceAllocator allocator, DateTime now, CancellationToken ct)
    {
        if (owner.PrintJobId is not Guid jobId)
        {
            return false;
        }

        var prior = await ReadEarlyReportsAsync(db, owner, ct);
        bool observed = false;
        foreach (var report in page.EarlyReports)
        {
            var witness = new EarlyHistoryReport(report.Id, report.Start, endpoint, report.Completed);
            if (prior.Count(r => r.Completed == report.Completed) >= 2 || prior.Contains(witness) ||
                (!string.IsNullOrWhiteSpace(owner.BackendJobId) && owner.BackendJobId != report.Id))
            {
                continue;
            }

            prior.Add(witness);
            db.QueueDispatchOutbox.Add(new QueueDispatchOutbox
            {
                Id = Guid.NewGuid(),
                Sequence = await allocator.AllocateAsync(db, ct),
                AggregateType = nameof(PrintJob),
                AggregateId = jobId,
                AttemptId = owner.Id,
                PrinterId = owner.PrinterId,
                EventType = HistoryObservationEventType,
                Status = QueueOutboxEventStatus.Published,
                SchemaVersion = QueueEventSchemaVersions.Current,
                PayloadJson = JsonSerializer.Serialize(witness, PayloadOptions),
                CreatedAtUtc = now,
                CompletedAtUtc = now,
            });
            observed = true;
        }

        return observed;
    }

    internal sealed record EarlyHistoryReport(string Id, long Start, string EndpointHash, bool Completed)
    {
        internal void Retire(JobStateHistory transition)
        {
            transition.RetiredBackendJobId = Id;
            transition.RetiredEndpointHash = EndpointHash;
            transition.RetiredStartMin = Start;
            transition.RetiredStartMax = Start;
        }
    }

    private static async Task<List<EarlyHistoryReport>> ReadEarlyReportsAsync(
        AppDbContext db, QueueDispatchAttempt owner, CancellationToken ct)
    {
        var payloads = await db.QueueDispatchOutbox.AsNoTracking()
            .Where(e => e.AttemptId == owner.Id && e.EventType == HistoryObservationEventType &&
                e.PrinterId == owner.PrinterId && e.AggregateId == owner.PrintJobId)
            .Select(e => e.PayloadJson).Take(4).ToListAsync(ct);
        return payloads.Select(json => JsonSerializer.Deserialize<EarlyHistoryReport>(json, PayloadOptions)
            ?? throw new JsonException("Missing history observation.")).ToList();
    }

    // Caller holds the printer lock and has already confirmed the physical
    // outcome. A history witness can supply an import key, never credit or intent.
    internal static async Task<EarlyHistoryReport?> ConfirmEarlyReportAsync(
        AppDbContext db, QueueDispatchAttempt owner, bool completed, DateTime latestStart, CancellationToken ct,
        IEnumerable<(string Id, long Start, bool Completed)>? deferred = null)
    {
        if (owner.Outcome != DispatchAttemptOutcome.Accepted || owner.PrinterEndpointHashAtClaim is null)
        {
            return null;
        }

        var reports = await ReadEarlyReportsAsync(db, owner, ct);
        if (deferred is not null)
        {
            reports.AddRange(deferred.Select(r =>
                new EarlyHistoryReport(r.Id, r.Start, owner.PrinterEndpointHashAtClaim, r.Completed)));
        }

        var candidates = reports.Where(r => r.Completed == completed).Distinct().ToList();
        if (candidates.Count != 1)
        {
            return null;
        }

        var report = candidates[0];
        if (report.EndpointHash != owner.PrinterEndpointHashAtClaim ||
            (!string.IsNullOrWhiteSpace(owner.BackendJobId) && owner.BackendJobId != report.Id) ||
            report.Start < AbortHistoryProtection.UnixSecond(owner.ClaimedAtUtc) ||
            report.Start > AbortHistoryProtection.UnixSecond(latestStart))
        {
            return null;
        }

        // OctoPrint's bare filename can belong to an older, independently
        // stored run. Only a distinct positive second disambiguates it.
        bool fileOccurrences = await db.Printers.AsNoTracking().AnyAsync(
            p => p.Id == owner.PrinterId && p.Backend == (int)PrinterBackend.OctoPrint, ct);
        string qualifiedId = AbortHistoryProtection.QualifiedId(report.Id, report.Start);
        var competing = await db.PrintJobs.AsNoTracking()
            .Where(j => j.SourcePrinterId == owner.PrinterId && j.Id != owner.PrintJobId &&
                (j.ExternalJobId == report.Id || (fileOccurrences && j.ExternalJobId == qualifiedId)))
            .Select(j => new { j.ExternalJobId, j.ActualStartTime })
            .ToListAsync(ct);
        if (competing.Any(row => !fileOccurrences || row.ExternalJobId == qualifiedId ||
            row.ActualStartTime is not DateTime start || start <= DateTime.UnixEpoch ||
            AbortHistoryProtection.UnixSecond(start) == report.Start))
        {
            return null;
        }

        return report;
    }

    internal static BackendControlPayload? ReadAbort(string json, QueueDispatchAttempt attempt)
    {
        try
        {
            var payload = JsonSerializer.Deserialize<BackendControlPayload>(json, PayloadOptions);
            return payload is { Operation: "abort" } && MatchesAbortAttempt(payload, attempt) ? payload : null;
        }
        catch (JsonException)
        {
            // The consumer dead-letters invalid receipts; they cannot defer a callback.
            return null;
        }
    }

    internal static async Task<bool> HasAbortFenceAsync(
        AppDbContext db, QueueDispatchAttempt attempt, CancellationToken ct)
    {
        var observations = await LoadObservationsAsync(db, attempt, forCallback: false, ct);
        return observations.Any(o => ReadAbort(o.PayloadJson, attempt) is not null);
    }

    internal static bool CanSupplyTerminalIntent(QueueDispatchOutbox command) =>
        command.FailureCode is not ("abort_in_flight" or "abort_rejected_cancelled" or DirectControlInFlight or SupersededObservation);

    // Start can settle between registration and the caller giving up. Superseding a
    // Starting receipt retires its intent, not the provider task. Use creation time
    // because a callback can force immediate reconciliation and manual review.
    internal static Task<bool> HasRecentSenderAsync(
        AppDbContext db, QueueDispatchAttempt attempt, DateTime now, CancellationToken ct) =>
        db.QueueDispatchOutbox.AnyAsync(
            c => c.EventType == ObservationEventType && c.AttemptId == attempt.Id && c.PrinterId == attempt.PrinterId &&
                c.CreatedAtUtc >= now - StaleLeaseAge &&
                ((c.Status == QueueOutboxEventStatus.Processing &&
                  (c.FailureCode == DirectControlInFlight || c.FailureCode == "abort_in_flight" || c.FailureCode == "backend_control_unknown")) ||
                 (c.JobStatus == nameof(PrintJobStatus.Starting) && c.FailureCode == SupersededObservation) ||
                 c.FailureCode == "manual_control_reconciliation_required"),
            ct);

    internal static async Task<bool> HasLiveAbortAsync(
        AppDbContext db, QueueDispatchAttempt attempt, DateTime now, CancellationToken ct)
    {
        var observations = await LoadObservationsAsync(db, attempt, forCallback: true, ct);
        return observations.Any(o => o.FailureCode == "abort_in_flight" && o.LastAttemptedAtUtc >= now - StaleLeaseAge &&
            ReadAbort(o.PayloadJson, attempt) is not null);
    }

    private static Task<List<QueueDispatchOutbox>> LoadObservationsAsync(
        AppDbContext db, QueueDispatchAttempt attempt, bool forCallback, CancellationToken ct)
    {
        var observations = db.QueueDispatchOutbox.AsNoTracking()
            .Where(c => c.EventType == ObservationEventType && c.PrinterId == attempt.PrinterId &&
                c.AggregateId == attempt.PrintJobId && c.AttemptId == attempt.Id);

        // Supersession retires the intent, not the source of an uncertain Start.
        // Never allow a retired observation to receive callbacks or supply a requeue.
        bool uncertainStart = attempt.Outcome is DispatchAttemptOutcome.Unknown or DispatchAttemptOutcome.InProgress;
        var eligible = forCallback
            ? observations.Where(c => c.Status == QueueOutboxEventStatus.Processing && c.FailureCode != "abort_rejected_cancelled")
            : observations.Where(c => c.Status == QueueOutboxEventStatus.Processing ||
                c.FailureCode == "manual_control_reconciliation_required" ||
                (uncertainStart && c.FailureCode == SupersededObservation));
        return eligible.OrderByDescending(c => c.Sequence).ToListAsync(ct);
    }

    // Only update callback evidence. A competing poll can advance the revision, but a
    // published or superseded receipt must never be revived by a late callback.
    internal static async Task<bool> TryRecordCancellationAsync(
        AppDbContext db, QueueDispatchAttempt attempt, CancellationToken ct, RetiringAbort? retiring = null)
    {
        DateTime? liveSince = retiring?.NowUtc - StaleLeaseAge;
        var observations = await LoadObservationsAsync(db, attempt, forCallback: true, ct);
        foreach (QueueDispatchOutbox observation in observations)
        {
            if (observation.Id == retiring?.Id || ReadAbort(observation.PayloadJson, attempt) is not { } payload)
            {
                continue;
            }

            string json = JsonSerializer.Serialize(
                payload with { BackendJobId = attempt.BackendJobId, CancellationObserved = true }, JsonSerializerOptions.Web);

            // An abandoned registration can pass evidence to a live sender or an unknown
            // delivery, never back to itself or another abandoned registration.
            int marked = await db.QueueDispatchOutbox
                .Where(c => c.Id == observation.Id && c.Status == QueueOutboxEventStatus.Processing &&
                    c.FailureCode != "abort_rejected_cancelled" &&
                    (liveSince == null || c.FailureCode == "backend_control_unknown" ||
                        (c.FailureCode == "abort_in_flight" && c.LastAttemptedAtUtc >= liveSince)) &&
                    c.AttemptId == attempt.Id && db.PrinterDispatchStates.Any(s =>
                        s.PrinterId == attempt.PrinterId && s.ActiveDispatchAttemptId == attempt.Id && s.ActiveJobId == attempt.PrintJobId))
                .ExecuteUpdateAsync(
                    set => set.SetProperty(c => c.PayloadJson, json)
                        .SetProperty(c => c.Revision, c => c.Revision + 1)
                        .SetProperty(c => c.LastAttemptedAtUtc, c => c.FailureCode == "abort_in_flight"
                            ? c.LastAttemptedAtUtc : DateTime.UnixEpoch), ct);
            if (marked == 1)
            {
                return true;
            }

            // A rejection between selection and update must not obscure an earlier pending Abort.
        }

        return false;
    }

    // Caller holds the printer lock. Retire the source together with the handoff or the
    // terminal write, never allowing two expired receipts to pass the same evidence back.
    internal static async Task<bool> DeferCancellationFallbackAsync(
        AppDbContext db, QueueDispatchAttempt attempt, RetiringAbort retiring, bool terminalWrite, CancellationToken ct)
    {
        QueueDispatchOutbox? source = await db.QueueDispatchOutbox.SingleOrDefaultAsync(
            c => c.Id == retiring.Id && c.Revision == retiring.Revision && c.Status == QueueOutboxEventStatus.Processing &&
                c.EventType == ObservationEventType && c.AttemptId == attempt.Id && c.PrinterId == attempt.PrinterId &&
                c.AggregateId == attempt.PrintJobId,
            ct);
        if (source is null || ReadAbort(source.PayloadJson, attempt) is not { CancellationObserved: true })
        {
            return true;
        }

        bool transferred = await TryRecordCancellationAsync(db, attempt, ct, retiring);
        if (transferred || terminalWrite)
        {
            SupersedeObservation(source, retiring.NowUtc);
        }

        return transferred;
    }

    // Avoid external effects for an already-visible peer. The terminal writer checks
    // again under the same lock after any backend/Spoolman I/O.
    private static async Task<bool> TryHandOffCancellationAsync(
        AppDbContext db, QueueDispatchAttempt attempt, RetiringAbort retiring, CancellationToken ct)
    {
        await using QueueOutboxTransactionScope transaction = await QueueOutboxTransactionScope.BeginAsync(db, ct);
        await LockPrinterAsync(db, attempt.PrinterId, ct);
        if (!await DeferCancellationFallbackAsync(db, attempt, retiring, terminalWrite: false, ct))
        {
            return false;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private static bool MatchesAbortAttempt(BackendControlPayload payload, [NotNullWhen(true)] QueueDispatchAttempt? attempt) =>
        attempt is not null && attempt.Id == payload.AttemptId && attempt.PrintJobId == payload.JobId &&
        attempt.PrinterId == payload.PrinterId &&
        (payload.BackendJobId is null || payload.BackendJobId == attempt.BackendJobId);

    private static bool MatchesDurableAbort(
        BackendControlPayload payload, QueueDispatchAttempt? attempt, ControlPrinterSnapshot? source) =>
        source is not null && MatchesAbortAttempt(payload, attempt) &&
        attempt.BackendCallPhase != DispatchBackendCallPhase.Terminal && source.MatchesDurableClaim(attempt);

    /// <summary>
    /// Dead-letter code for a lifecycle command that timed out waiting for another command's
    /// printer barrier. It never reached hardware, so it does not block reissue.
    /// </summary>
    public const string BarrierTimeoutFailureCode = "control_barrier_timeout";

    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StaleLeaseAge = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ManualReviewAge = TimeSpan.FromHours(24);
    private static readonly TimeSpan FenceConflictRetryDelay = TimeSpan.FromSeconds(5);
    private const int MaxFenceConflictAttempts = 120;
    private static readonly TimeSpan ReconcileFailureLogInterval = TimeSpan.FromMinutes(5);

    // Touched only by the single consumer loop. Repeated failures for one stale command log at
    // Error once per interval so a permanently failing row cannot flood the error log.
    private readonly Dictionary<Guid, DateTime> _reconcileFailureLoggedAt = [];
    private static readonly JsonSerializerOptions PayloadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunCycleAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Backend control command scan failed.");
            }

            await Task.Delay(PollInterval, _timeProvider, stoppingToken);
        }
    }

    // Each stage is isolated so a failed stale-command scan never skips pending work
    // for other printers. Only shutdown cancellation propagates.
    internal async Task RunCycleAsync(CancellationToken ct)
    {
        try
        {
            await RecoverStaleLeasesAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Backend control stale-command recovery scan failed; continuing with pending commands.");
        }

        try
        {
            await ProcessPendingAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "Backend control pending-command scan failed.");
        }
    }

    internal async Task RecoverStaleLeasesAsync(CancellationToken ct)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        DateTime cutoff = _timeProvider.GetUtcNow().UtcDateTime - StaleLeaseAge;
        List<Guid> stale = await db.QueueDispatchOutbox
            .AsNoTracking()
            .Where(command =>
                (command.EventType == EventType || command.EventType == ObservationEventType) &&
                command.Status == QueueOutboxEventStatus.Processing &&
                command.LastAttemptedAtUtc < cutoff)
            .OrderByDescending(command => command.FailureCode == "abort_in_flight" || command.FailureCode == "abort_rejected_cancelled")
            .Select(command => command.Id)
            .ToListAsync(ct);

        foreach (Guid failedId in _reconcileFailureLoggedAt.Keys.Except(stale).ToList())
        {
            _reconcileFailureLoggedAt.Remove(failedId);
        }

        foreach (Guid commandId in stale)
        {
            try
            {
                await ReconcileProcessingCommandAsync(commandId, ct);
                _reconcileFailureLoggedAt.Remove(commandId);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                // Reconciliation only probes and settles; it never resends. A failed settlement
                // rolls back, leaving the receipt and barrier for the next scan to retry.
                DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
                bool repeat = _reconcileFailureLoggedAt.TryGetValue(commandId, out DateTime loggedAt) &&
                    now - loggedAt < ReconcileFailureLogInterval;
                if (!repeat)
                {
                    _reconcileFailureLoggedAt[commandId] = now;
                }

                logger.Log(
                    repeat ? LogLevel.Debug : LogLevel.Error,
                    exception,
                    "Stale backend control command {CommandId} could not be reconciled; continuing the recovery scan.",
                    commandId);
            }
        }
    }

    internal async Task ProcessPendingAsync(CancellationToken ct)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        List<Guid> commandIds = await db.QueueDispatchOutbox
            .AsNoTracking()
            .Where(command =>
                command.EventType == EventType &&
                command.Status == QueueOutboxEventStatus.Pending &&
                (command.RetryAfterUtc == null || command.RetryAfterUtc <= now))
            .OrderBy(command => command.Sequence)
            .Select(command => command.Id)
            .Take(10)
            .ToListAsync(ct);

        foreach (Guid commandId in commandIds)
        {
            try
            {
                await ProcessOneAsync(commandId, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                logger.LogError(
                            exception,
                            "Backend control command {CommandId} failed; continuing the current poll batch.",
                            commandId);
            }
        }
    }

    private async Task ProcessOneAsync(Guid commandId, CancellationToken ct)
    {
        BackendControlPayload payload;
        await using (AsyncServiceScope leaseScope = scopeFactory.CreateAsyncScope())
        {
            AppDbContext leaseDb = leaseScope.ServiceProvider.GetRequiredService<AppDbContext>();
            QueueDispatchOutbox? command = await leaseDb.QueueDispatchOutbox
                .FirstOrDefaultAsync(candidate => candidate.Id == commandId, ct);
            if (command is null || command.Status != QueueOutboxEventStatus.Pending)
            {
                return;
            }

            try
            {
                payload = JsonSerializer.Deserialize<BackendControlPayload>(
                    command.PayloadJson,
                    PayloadOptions)
                    ?? throw new JsonException("Control command payload was empty.");
            }
            catch (JsonException exception)
            {
                command.Status = QueueOutboxEventStatus.DeadLettered;
                command.FailureCode = "invalid_control_command";
                command.LastError = exception.Message;
                command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                await leaseDb.SaveChangesAsync(ct);
                return;
            }

            if (payload.JobId == Guid.Empty ||
                payload.PrinterId == Guid.Empty ||
                !payload.AttemptId.HasValue ||
                !TryParseOperation(payload.Operation, out _))
            {
                command.Status = QueueOutboxEventStatus.DeadLettered;
                command.FailureCode = "invalid_control_command";
                command.LastError = "Control command identifiers, attempt, or operation are invalid.";
                command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                await leaseDb.SaveChangesAsync(ct);
                return;
            }

            PrinterDispatchState? dispatchState = await leaseDb.PrinterDispatchStates
                .SingleOrDefaultAsync(
                    state => state.PrinterId == payload.PrinterId,
                    ct);
            if (dispatchState?.ActiveJobId != payload.JobId ||
                dispatchState.ActiveDispatchAttemptId != payload.AttemptId)
            {
                command.Status = QueueOutboxEventStatus.DeadLettered;
                command.FailureCode = "control_attempt_fence_conflict";
                command.LastError = "The active dispatch attempt changed before hardware control.";
                command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                await leaseDb.SaveChangesAsync(ct);
                return;
            }

            if (dispatchState.PhysicalControlCommandId.HasValue &&
                dispatchState.PhysicalControlCommandId != command.Id)
            {
                await DeferFenceConflictAsync(
                    leaseDb,
                    leaseScope.ServiceProvider.GetRequiredService<IDbOutboxSequenceAllocator>(),
                    command,
                    payload,
                    ct);
                return;
            }

            dispatchState.PhysicalControlCommandId = command.Id;
            dispatchState.PhysicalControlAttemptId = payload.AttemptId;
            dispatchState.PhysicalControlOperation = payload.Operation;
            dispatchState.PhysicalControlActorSubject = payload.ActorSubject;
            DateTime leasedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
            dispatchState.PhysicalControlStartedAtUtc = leasedAtUtc;
            dispatchState.PhysicalControlRequiresReconciliation = false;
            command.Status = QueueOutboxEventStatus.Processing;
            command.AttemptCount++;
            command.LastAttemptedAtUtc = leasedAtUtc;
            command.LastError = null;
            try
            {
                await leaseDb.SaveChangesAsync(ct);
            }
            catch (DbUpdateConcurrencyException)
            {
                return;
            }
        }

        try
        {
            await using AsyncServiceScope callScope = scopeFactory.CreateAsyncScope();
            IPrintersService printers = callScope.ServiceProvider.GetRequiredService<IPrintersService>();
            if (!TryParseOperation(payload.Operation, out BackendControlOperation operation))
            {
                await ApplyRejectedAsync(
                    commandId,
                    payload,
                    "invalid_control_command",
                    "The lifecycle command operation is invalid.",
                    ct);
                return;
            }

            ControlPrinterSnapshot? abortSource = null;
            if (operation == BackendControlOperation.Abort)
            {
                AppDbContext db = callScope.ServiceProvider.GetRequiredService<AppDbContext>();
                abortSource = await ControlPrinterSnapshot.ReadAsync(db, payload.PrinterId, ct);
                QueueDispatchAttempt? attempt = await db.QueueDispatchAttempts.FindAsync([payload.AttemptId.Value], ct);
                if (!MatchesDurableAbort(payload, attempt, abortSource))
                {
                    await ApplyRejectedAsync(commandId, payload, "abort_not_sent",
                        "Cannot confirm the original printer for this queued Abort.", ct);
                    return;
                }
            }

            BackendControlOutcome outcome = abortSource is not null
                ? await printers.ExecuteQueuedAbortAsync(payload.PrinterId, abortSource.Revision, ct)
                : await printers.ExecuteControlAsync(payload.PrinterId, operation, ct);
            switch (outcome.Status)
            {
                case BackendControlStatus.Accepted:
                    await ApplyAcceptedAsync(commandId, payload, ct, probeSource: abortSource);
                    break;
                case BackendControlStatus.Rejected:
                    await ApplyRejectedAsync(
                        commandId,
                        payload,
                        outcome.ErrorCode ?? "backend_control_rejected",
                        outcome.ErrorDetail ?? "The backend rejected the lifecycle command.",
                        ct,
                        outcome.ErrorCode == "abort_not_sent" ? null : abortSource);
                    break;
                default:
                    string unknownDetail = outcome.ErrorDetail ??
                        "The backend lifecycle command requires reconciliation.";
                    await ApplyUnknownAsync(
                        commandId,
                        unknownDetail,
                        ct);
                    break;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            await ApplyUnknownAsync(commandId, exception.Message, ct);
        }
    }

    private async Task DeferFenceConflictAsync(
        AppDbContext db,
        IDbOutboxSequenceAllocator allocator,
        QueueDispatchOutbox command,
        BackendControlPayload payload,
        CancellationToken ct)
    {
        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        command.AttemptCount++;
        command.LastAttemptedAtUtc = now;
        command.LastError = "Another physical command owns the printer barrier.";
        if (command.AttemptCount < MaxFenceConflictAttempts &&
            command.CreatedAtUtc > now - ManualReviewAge)
        {
            command.Status = QueueOutboxEventStatus.Pending;
            command.FailureCode = "physical_control_fence_conflict";
            command.RetryAfterUtc = now + FenceConflictRetryDelay;
            await db.SaveChangesAsync(ct);
            return;
        }

        // The command never acquired the barrier, so it never reached the printer. Use a
        // distinct code: unlike manual_control_reconciliation_required (an indeterminate
        // hardware call), this must not block reissue or stop start reconciliation.
        command.Status = QueueOutboxEventStatus.DeadLettered;
        command.FailureCode = BarrierTimeoutFailureCode;
        command.LastError =
            "The lifecycle command could not acquire the printer barrier and never reached the printer.";
        command.CompletedAtUtc = now;
        command.RetryAfterUtc = null;
        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        PrintJob? job = await db.PrintJobs
            .FirstOrDefaultAsync(candidate => candidate.Id == payload.JobId, ct);
        if (job is not null)
        {
            await QueueLifecycleEventWriter.AddEventAsync(
                db,
                allocator,
                QueueLifecycleEventWriter.EventTypeControlRejected,
                job.Id,
                payload.PrinterId,
                payload.AttemptId,
                job.RowVersion,
                command.FailureCode,
                JsonSerializer.Serialize(new
                {
                    jobId = job.Id,
                    printerId = payload.PrinterId,
                    attemptId = payload.AttemptId,
                    operation = payload.Operation,
                    failureCode = command.FailureCode,
                }),
                failureRetryable: false,
                failureRequiresReconciliation: true,
                ct: ct,
                timeProvider: _timeProvider);
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task ApplyAcceptedAsync(
        Guid commandId,
        BackendControlPayload payload,
        CancellationToken ct,
        double? historyStart = null,
        ControlPrinterSnapshot? probeSource = null)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IDbOutboxSequenceAllocator allocator =
            scope.ServiceProvider.GetRequiredService<IDbOutboxSequenceAllocator>();
        QueueDispatchOutbox? command = await db.QueueDispatchOutbox
            .FirstOrDefaultAsync(candidate => candidate.Id == commandId, ct);
        PrintJob? job = await db.PrintJobs
            .FirstOrDefaultAsync(candidate => candidate.Id == payload.JobId, ct);
        PrinterDispatchState? dispatchState = await db.PrinterDispatchStates
            .FirstOrDefaultAsync(candidate => candidate.PrinterId == payload.PrinterId, ct);
        if (command is null || command.Status != QueueOutboxEventStatus.Processing)
        {
            return;
        }

        if (job is null || dispatchState is null ||
            !payload.AttemptId.HasValue ||
            dispatchState.ActiveJobId != payload.JobId ||
            dispatchState.ActiveDispatchAttemptId != payload.AttemptId ||
            !MatchesControlOwner(dispatchState, command, payload) ||
            job.AssignedPrinterId != payload.PrinterId ||
            !job.Status.OccupiesPrinter())
        {
            if (command.EventType == ObservationEventType)
            {
                SupersedeObservation(command, _timeProvider.GetUtcNow().UtcDateTime);
                await db.SaveChangesAsync(ct);
                return;
            }

            if (job is null || dispatchState is null)
            {
                return;
            }

            if (dispatchState.PhysicalControlCommandId == command.Id &&
                dispatchState.PhysicalControlAttemptId == payload.AttemptId)
            {
                ClearPhysicalBarrier(dispatchState);
            }

            command.Status = QueueOutboxEventStatus.DeadLettered;
            command.FailureCode = "control_attempt_fence_conflict";
            command.LastError = "The active dispatch attempt changed before control completion.";
            command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
            await db.SaveChangesAsync(ct);
            return;
        }

        QueueDispatchAttempt? observedAbort = null;
        if (command.EventType == ObservationEventType && payload.Operation == "abort")
        {
            if (dispatchState.PhysicalControlCommandId == payload.AttemptId && dispatchState.PhysicalControlOperation == "start")
            {
                return;
            }

            observedAbort = await db.QueueDispatchAttempts.FindAsync([payload.AttemptId.Value], ct);
            if (!MatchesAbortAttempt(payload, observedAbort) || observedAbort.BackendCallPhase == DispatchBackendCallPhase.Terminal)
            {
                SupersedeObservation(command, _timeProvider.GetUtcNow().UtcDateTime);
                await db.SaveChangesAsync(ct);
                return;
            }
        }

        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        if (probeSource is not null || payload.Operation == "abort")
        {
            await LockPrinterAsync(db, payload.PrinterId, ct);
            var current = await ControlPrinterSnapshot.ReadAsync(db, payload.PrinterId, ct);
            if (probeSource != current || (observedAbort is not null && probeSource?.MatchesClaim(observedAbort) != true) ||
                (command.EventType == EventType && payload.Operation == "abort" &&
                 !MatchesDurableAbort(payload, await db.QueueDispatchAttempts.FindAsync([payload.AttemptId.Value], ct), current)))
            {
                RequireEndpointReview(command);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }
        }

        await ApplyTransitionAsync(db, allocator, command, job, dispatchState, payload, _timeProvider, ct, historyStart);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task ApplyTransitionAsync(
        AppDbContext db,
        IDbOutboxSequenceAllocator allocator,
        QueueDispatchOutbox command,
        PrintJob job,
        PrinterDispatchState dispatchState,
        BackendControlPayload payload,
        TimeProvider clock,
        CancellationToken ct,
        double? historyStart = null)
    {
        DateTime now = clock.GetUtcNow().UtcDateTime;
        PrintJobStatus fromStatus = job.Status;
        bool pause = string.Equals(payload.Operation, "pause", StringComparison.Ordinal);
        bool resume = string.Equals(payload.Operation, "resume", StringComparison.Ordinal);
        bool abort = string.Equals(payload.Operation, "abort", StringComparison.Ordinal);
        bool terminalControl = !pause && !resume;
        DateTime? originalStart = job.ActualStartTime;
        job.Status = payload.Operation switch
        {
            "pause" => PrintJobStatus.Paused,
            "resume" => PrintJobStatus.Printing,
            "abort" => PrintJobStatus.Queued,
            _ => PrintJobStatus.Cancelled,
        };
        job.ActualStartTime = abort ? null : job.ActualStartTime;
        job.ActualEndTime = terminalControl && !abort ? now : null;
        job.UpdatedAt = now;

        if (terminalControl)
        {
            dispatchState.ActiveJobId = null;
            dispatchState.ActiveDispatchAttemptId = null;
            dispatchState.QueueRevision++;
            ClearAcknowledgement(dispatchState);
        }

        if (abort)
        {
            await QueuePositionAllocator.EnsureAvailableAsync(db, job, payload.PrinterId, ct);
            dispatchState.InvalidateBedClearance(now);
        }

        // Interactive controls don't own a physical barrier. Never release another sender's lease.
        if (dispatchState.PhysicalControlCommandId == command.Id)
        {
            ClearPhysicalBarrier(dispatchState);
        }

        dispatchState.Revision++;

        QueueDispatchAttempt? attempt = null;
        if (payload.AttemptId.HasValue)
        {
            attempt = await db.QueueDispatchAttempts.FindAsync([payload.AttemptId.Value], ct);
            if (attempt is not null)
            {
                if (terminalControl)
                {
                    attempt.BackendCallPhase = DispatchBackendCallPhase.Terminal;
                    attempt.TerminalAtUtc = now;
                }
                else if (command.EventType == EventType && attempt.LegacyControlPrinterRevision is not null)
                {
                    // Pin the endpoint while the upgrade revision is still trustworthy. A later
                    // firmware refresh must not disconnect a settled Pause or Resume.
                    var source = await ControlPrinterSnapshot.ReadAsync(db, payload.PrinterId, ct);
                    if (source?.MatchesDurableClaim(attempt) == true)
                    {
                        attempt.PrinterEndpointHashAtClaim = source.EndpointHash;
                        attempt.LegacyControlPrinterRevision = null;
                    }
                }

                attempt.RequiresReconciliation = false;
                attempt.UpdatedAtUtc = now;
            }
        }

        command.Status = QueueOutboxEventStatus.Published;
        command.CompletedAtUtc = now;
        command.LastError = null;
        command.FailureCode = null;

        var transition = new JobStateHistory
        {
            Id = Guid.NewGuid(),
            JobId = job.Id,
            FromState = fromStatus.ToString(),
            ToState = job.Status.ToString(),
            TransitionedAtUtc = now,
            CreatedAt = now,
            RetiredPrinterId = abort ? payload.PrinterId : null,
            Notes = $"Hardware {payload.Operation} accepted",
        };
        if (abort && attempt is not null)
        {
            AbortHistoryProtection.RetireOccurrence(
                transition, job, attempt, originalStart, historyStart, attempt.PrinterEndpointHashAtClaim);
            if (transition.RetiredBackendJobId is null && !job.IsExternalPrint && !job.WasSeededFromHistory &&
                await ConfirmEarlyReportAsync(db, attempt, completed: false, now, ct) is { } report)
            {
                report.Retire(transition);
            }
        }

        db.JobStateHistories.Add(transition);
        string auditOperation = payload.Operation switch
        {
            "pause" => QueueAuditOperations.JobPause,
            "resume" => QueueAuditOperations.JobResume,
            "abort" => QueueAuditOperations.JobAbort,
            _ => QueueAuditOperations.JobCancel,
        };
        _ = QueueAuditWriter.Add(
            db,
            payload.ActorSubject,
            auditOperation,
            QueueAuditOutcomes.Success,
            nameof(PrintJob),
            resourceId: job.Id,
            printerId: payload.PrinterId,
            printJobId: job.Id,
            dispatchAttemptId: payload.AttemptId,
            jobRowVersion: job.RowVersion,
            dispatchStateRowVersion: dispatchState.RowVersion,
            detail: new { commandId = command.Id, payload.RequestedJobId, payload.Operation },
            timeProvider: clock);
        string lifecycleEventType = payload.Operation switch
        {
            "pause" => QueueLifecycleEventWriter.EventTypeJobPaused,
            "resume" => QueueLifecycleEventWriter.EventTypeJobResumed,
            "abort" => QueueLifecycleEventWriter.EventTypeJobAborted,
            _ => QueueLifecycleEventWriter.EventTypeJobCancelled,
        };
        await QueueLifecycleEventWriter.AddEventAsync(
            db,
            allocator,
            lifecycleEventType,
            job.Id,
            payload.PrinterId,
            payload.AttemptId,
            job.RowVersion,
            payload.Operation == "cancel" ? "job_cancelled" : null,
            QueueLifecycleEventWriter.BuildTerminalPayload(
                job.Id,
                payload.PrinterId,
                payload.AttemptId,
                job.Status.ToString(),
                job.JobKind?.ToString() ?? nameof(JobKind.Standard),
                payload.Operation == "cancel" ? "job_cancelled" : null),
            timeProvider: clock,
            ct: ct);
    }

    private async Task ApplyRejectedAsync(
        Guid commandId,
        BackendControlPayload payload,
        string errorCode,
        string errorDetail,
        CancellationToken ct,
        ControlPrinterSnapshot? probeSource = null)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IDbOutboxSequenceAllocator allocator =
            scope.ServiceProvider.GetRequiredService<IDbOutboxSequenceAllocator>();
        QueueDispatchOutbox? command = await db.QueueDispatchOutbox
            .FirstOrDefaultAsync(candidate => candidate.Id == commandId, ct);
        if (command is null || command.Status != QueueOutboxEventStatus.Processing)
        {
            return;
        }

        PrinterDispatchState? dispatchState = await db.PrinterDispatchStates
            .FirstOrDefaultAsync(candidate => candidate.PrinterId == payload.PrinterId, ct);
        if (ObservationLostFence(command, dispatchState))
        {
            SupersedeObservation(command, _timeProvider.GetUtcNow().UtcDateTime);
            await db.SaveChangesAsync(ct);
            return;
        }

        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        if (probeSource is not null)
        {
            await LockPrinterAsync(db, payload.PrinterId, ct);
            if (probeSource != await ControlPrinterSnapshot.ReadAsync(db, payload.PrinterId, ct))
            {
                RequireEndpointReview(command);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return;
            }
        }

        await StageRejectionAsync(db, allocator, command, dispatchState, payload, errorCode, errorDetail, _timeProvider, ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    internal static async Task<bool> TryStageTerminalRejectionAsync(
        AppDbContext db, IDbOutboxSequenceAllocator allocator, PrinterDispatchState state,
        QueueDispatchAttempt attempt, DurableAbortRejection rejection, CancellationToken ct)
    {
        QueueDispatchOutbox? command = await db.QueueDispatchOutbox.SingleOrDefaultAsync(
            c => c.Id == rejection.Id && c.Revision == rejection.Revision && c.Status == QueueOutboxEventStatus.Processing &&
                c.EventType == EventType && c.AttemptId == attempt.Id && c.PrinterId == attempt.PrinterId &&
                c.AggregateId == attempt.PrintJobId,
            ct);
        if (command is null || ReadAbort(command.PayloadJson, attempt) is not { } payload ||
            payload.BackendJobId != attempt.BackendJobId || !MatchesControlOwner(state, command, payload))
        {
            return false;
        }

        await StageRejectionAsync(db, allocator, command, state, payload, "control_not_applied",
            "Exact history shows a terminal result other than cancellation.", rejection.Clock, ct);
        return true;
    }

    private static async Task StageRejectionAsync(
        AppDbContext db, IDbOutboxSequenceAllocator allocator, QueueDispatchOutbox command,
        PrinterDispatchState? dispatchState, BackendControlPayload payload, string errorCode,
        string errorDetail, TimeProvider clock, CancellationToken ct)
    {
        Guid commandId = command.Id;
        if (dispatchState?.PhysicalControlCommandId == commandId &&
            dispatchState.PhysicalControlAttemptId == payload.AttemptId)
        {
            ClearPhysicalBarrier(dispatchState);
        }

        command.LastError = errorDetail[..Math.Min(errorDetail.Length, 2047)];
        command.FailureCode = errorCode;
        command.Status = QueueOutboxEventStatus.DeadLettered;
        command.CompletedAtUtc = clock.GetUtcNow().UtcDateTime;
        _ = QueueAuditWriter.Add(
            db,
            payload.ActorSubject,
            QueueAuditOperation(payload.Operation),
            QueueAuditOutcomes.Denied,
            nameof(PrintJob),
            resourceId: payload.JobId,
            printerId: payload.PrinterId,
            printJobId: payload.JobId,
            dispatchAttemptId: payload.AttemptId,
            reasonCode: errorCode,
            detail: new { commandId });
        PrintJob? job = await db.PrintJobs
            .FirstOrDefaultAsync(candidate => candidate.Id == payload.JobId, ct);
        if (job is not null)
        {
            await QueueLifecycleEventWriter.AddEventAsync(
                db,
                allocator,
                QueueLifecycleEventWriter.EventTypeControlRejected,
                job.Id,
                payload.PrinterId,
                payload.AttemptId,
                job.RowVersion,
                errorCode,
                JsonSerializer.Serialize(new
                {
                    jobId = job.Id,
                    printerId = payload.PrinterId,
                    attemptId = payload.AttemptId,
                    operation = payload.Operation,
                    failureCode = errorCode,
                }),
                failureRetryable: false,
                failureRequiresReconciliation: false,
                ct: ct,
                timeProvider: clock);
        }
    }

    private async Task ApplyUnknownAsync(
        Guid commandId,
        string errorDetail,
        CancellationToken ct,
        ControlPrinterSnapshot? fallbackSource = null)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        IDbOutboxSequenceAllocator allocator =
            scope.ServiceProvider.GetRequiredService<IDbOutboxSequenceAllocator>();
        QueueDispatchOutbox? command = await db.QueueDispatchOutbox
            .FirstOrDefaultAsync(candidate => candidate.Id == commandId, ct);
        if (command is null || command.Status != QueueOutboxEventStatus.Processing)
        {
            return;
        }

        DateTime now = _timeProvider.GetUtcNow().UtcDateTime;
        bool rejected = command.FailureCode == "abort_rejected_cancelled";
        bool abandoned = command.EventType == ObservationEventType && command.FailureCode == "abort_in_flight";
        bool firstUnknown = !rejected && !abandoned && command.FailureCode != "backend_control_unknown";
        PrinterDispatchState? dispatchState = await db.PrinterDispatchStates
            .FirstOrDefaultAsync(candidate => candidate.PrinterId == command.PrinterId, ct);
        if (ObservationLostFence(command, dispatchState))
        {
            SupersedeObservation(command, now);
            await db.SaveChangesAsync(ct);
            return;
        }

        if (dispatchState?.PhysicalControlCommandId == commandId)
        {
            dispatchState.PhysicalControlRequiresReconciliation = true;
        }

        if (abandoned || command.CreatedAtUtc <= now - ManualReviewAge)
        {
            if (fallbackSource is not null && command.EventType == ObservationEventType &&
                JsonSerializer.Deserialize<BackendControlPayload>(command.PayloadJson, PayloadOptions) is
                { Operation: "abort", CancellationObserved: true } deferred)
            {
                var retiring = new RetiringAbort(command.Id, command.Revision, now);
                if (!abandoned && await db.QueueDispatchAttempts.AsNoTracking()
                    .SingleOrDefaultAsync(a => a.Id == deferred.AttemptId, ct) is { } attempt &&
                    await TryHandOffCancellationAsync(db, attempt, retiring, ct))
                {
                    return;
                }

                if (await RecordTerminalAsync(deferred, completed: false, "Printer reported cancellation; Abort unconfirmed.", fallbackSource, ct, retiring) ||
                    !await db.QueueDispatchOutbox.AnyAsync(c => c.Id == commandId && c.Revision == retiring.Revision, ct))
                {
                    // Either the terminal transaction retired this receipt or another writer owns its next revision.
                    return;
                }
            }

            RequireManualReview(command, now, abandoned);
        }
        else
        {
            command.Status = QueueOutboxEventStatus.Processing;
            if (!rejected)
            {
                command.FailureCode = "backend_control_unknown";
            }

            command.LastError = errorDetail[..Math.Min(errorDetail.Length, 2047)];
        }

        command.LastAttemptedAtUtc = now;
        command.RetryAfterUtc = null;
        await using QueueOutboxTransactionScope transaction =
            await QueueOutboxTransactionScope.BeginAsync(db, ct);
        if (firstUnknown)
        {
            PrintJob? job = await db.PrintJobs
                .FirstOrDefaultAsync(candidate => candidate.Id == command.AggregateId, ct);
            if (job is not null)
            {
                await QueueLifecycleEventWriter.AddEventAsync(
                    db,
                    allocator,
                    QueueLifecycleEventWriter.EventTypeControlUnknown,
                    job.Id,
                    command.PrinterId,
                    command.AttemptId,
                    job.RowVersion,
                    "backend_control_unknown",
                    JsonSerializer.Serialize(new
                    {
                        jobId = job.Id,
                        printerId = command.PrinterId,
                        attemptId = command.AttemptId,
                        failureCode = "backend_control_unknown",
                    }),
                    failureRetryable: false,
                    failureRequiresReconciliation: true,
                    ct: ct,
                    timeProvider: _timeProvider);
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private void RequireManualReview(QueueDispatchOutbox command, DateTime now, bool abandoned)
    {
        command.Status = QueueOutboxEventStatus.DeadLettered;
        command.FailureCode = "manual_control_reconciliation_required";
        command.LastError = abandoned
            ? "Abort delivery was never recorded; verify printer state."
            : "Backend control outcome remained indeterminate for 24 hours. The dispatch lease remains fenced for manual review.";
        command.CompletedAtUtc = now;
        logger.LogError("Backend control command {CommandId} requires manual reconciliation; the dispatch lease remains fenced", command.Id);
    }

    private void RequireEndpointReview(QueueDispatchOutbox command)
    {
        command.Status = QueueOutboxEventStatus.DeadLettered;
        command.FailureCode = "manual_control_reconciliation_required";
        command.LastError = "Cannot confirm original printer endpoint; verify the print manually.";
        command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
        logger.LogWarning("Control {CommandId} requires manual review: printer endpoint changed or is unknown", command.Id);
    }

    private async Task ReconcileProcessingCommandAsync(Guid commandId, CancellationToken ct)
    {
        BackendControlPayload payload;
        QueueDispatchAttempt? abortAttempt = null;
        DurableAbortRejection? durableAbort = null;
        ControlPrinterSnapshot probeEndpoint;
        RetiringAbort? rejectedWithCancellation = null;
        bool abandoned;
        await using (AsyncServiceScope scope = scopeFactory.CreateAsyncScope())
        {
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            QueueDispatchOutbox? command = await db.QueueDispatchOutbox
                .FirstOrDefaultAsync(candidate => candidate.Id == commandId, ct);
            if (command is null || command.Status != QueueOutboxEventStatus.Processing)
            {
                return;
            }

            // An abandoned sender marker isn't evidence of what was sent or accepted.
            if (command.EventType == ObservationEventType && command.FailureCode == DirectControlInFlight)
            {
                SupersedeObservation(command, _timeProvider.GetUtcNow().UtcDateTime);
                await db.SaveChangesAsync(ct);
                return;
            }

            try
            {
                payload = JsonSerializer.Deserialize<BackendControlPayload>(
                    command.PayloadJson,
                    PayloadOptions)
                    ?? throw new JsonException("Control command payload was empty.");
            }
            catch (JsonException exception)
            {
                command.Status = QueueOutboxEventStatus.DeadLettered;
                command.FailureCode = "invalid_control_command";
                command.LastError = exception.Message;
                command.CompletedAtUtc = _timeProvider.GetUtcNow().UtcDateTime;
                await db.SaveChangesAsync(ct);
                return;
            }

            PrinterDispatchState? state = await db.PrinterDispatchStates
                .AsNoTracking()
                .SingleOrDefaultAsync(
                    candidate => candidate.PrinterId == payload.PrinterId,
                    ct);
            if (state?.ActiveJobId != payload.JobId ||
                state.ActiveDispatchAttemptId != payload.AttemptId ||
                !MatchesControlOwner(state, command, payload))
            {
                if (command.EventType == ObservationEventType)
                {
                    SupersedeObservation(command, _timeProvider.GetUtcNow().UtcDateTime);
                    await db.SaveChangesAsync(ct);
                    return;
                }

                await ApplyRejectedAsync(
                    commandId,
                    payload,
                    "control_attempt_fence_conflict",
                    "The active dispatch ownership changed before reconciliation.",
                    ct);
                return;
            }

            bool observation = command.EventType == ObservationEventType;
            bool operatorAbort = observation && payload.Operation == "abort";
            abandoned = operatorAbort && command.FailureCode == "abort_in_flight";
            if (operatorAbort && command.FailureCode == "abort_rejected_cancelled")
            {
                rejectedWithCancellation = new RetiringAbort(command.Id, command.Revision, _timeProvider.GetUtcNow().UtcDateTime);
            }

            if (observation && state.PhysicalControlCommandId == payload.AttemptId && state.PhysicalControlOperation == "start")
            {
                // A still-live sender could start the print after an idle observation.
                return;
            }

            QueueDispatchAttempt? attempt = await db.QueueDispatchAttempts.AsNoTracking()
                .SingleOrDefaultAsync(a => a.Id == payload.AttemptId, ct);
            if (operatorAbort && (command.AggregateId != payload.JobId || command.PrinterId != payload.PrinterId ||
                command.AttemptId != payload.AttemptId || !MatchesAbortAttempt(payload, attempt) ||
                attempt.BackendCallPhase == DispatchBackendCallPhase.Terminal))
            {
                SupersedeObservation(command, _timeProvider.GetUtcNow().UtcDateTime);
                await db.SaveChangesAsync(ct);
                return;
            }

            // Each read has its own scope. Pin even legacy controls to one source
            // spanning status, detail and the locked settlement.
            var source = await ControlPrinterSnapshot.ReadAsync(db, payload.PrinterId, ct);
            if (source is null || (attempt?.PrinterEndpointHashAtClaim is { } hash && hash != source.EndpointHash) ||
                (!observation && payload.Operation == "abort" && !MatchesDurableAbort(payload, attempt, source)) ||
                (operatorAbort && attempt is not null && !source.MatchesClaim(attempt)))
            {
                RequireEndpointReview(command);
                await db.SaveChangesAsync(ct);
                return;
            }

            probeEndpoint = source;
            if (!observation && payload.Operation == "abort")
            {
                abortAttempt = attempt;
                durableAbort = new DurableAbortRejection(command.Id, command.Revision, _timeProvider);
            }

            if (observation && attempt is not null)
            {
                if (abandoned && !payload.CancellationObserved)
                {
                    // Save against the revision we inspected so a racing callback can still be recovered.
                    RequireManualReview(command, _timeProvider.GetUtcNow().UtcDateTime, abandoned: true);
                    await db.SaveChangesAsync(ct);
                    return;
                }

                if (rejectedWithCancellation is not null || abandoned)
                {
                    var retiring = rejectedWithCancellation ?? new RetiringAbort(command.Id, command.Revision, _timeProvider.GetUtcNow().UtcDateTime);
                    if (await TryHandOffCancellationAsync(db, attempt, retiring, ct))
                    {
                        return;
                    }
                }

                // A concurrent start can learn the exact backend identity after the operator clicked.
                abortAttempt = operatorAbort ? attempt : null;
                payload = payload with
                {
                    BackendJobId = payload.BackendJobId ?? attempt.BackendJobId,
                    BackendFileIdentity = payload.BackendFileIdentity ?? attempt.BackendFileIdentity ?? attempt.BackendFileName,
                };
            }
        }

        if (!TryParseOperation(payload.Operation, out BackendControlOperation operation))
        {
            await ApplyRejectedAsync(
                commandId,
                payload,
                "invalid_control_command",
                "The lifecycle command operation is invalid.",
                ct);
            return;
        }

        using var timeout = new CancellationTokenSource(_probeTimeout, _timeProvider);
        using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);

        async Task<bool> ProbeChangedAsync()
        {
            // Provider reads resolve by ID. Even a port change that is reverted mid-read
            // advances the row revision, unlike the calibration configuration revision.
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            AppDbContext db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (probeEndpoint == await ControlPrinterSnapshot.ReadAsync(db, payload.PrinterId, ct))
            {
                return false;
            }

            await ApplyUnknownAsync(commandId, "Printer changed during control reconciliation.", ct);
            return true;
        }

        PrinterStatusDto status;
        try
        {
            status = await ProbeAsync((printers, token) => printers.GetStatusDtoAsync(payload.PrinterId, token), probe.Token);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            string reason = timeout.IsCancellationRequested ? "Backend control probe timed out." : "Printer status probe failed.";
            await ApplyUnknownAsync(commandId, reason, ct);
            return;
        }

        if (await ProbeChangedAsync())
        {
            return;
        }

        if (abandoned || rejectedWithCancellation is not null)
        {
            // Neither registration nor rejection proves delivery. An active printer
            // contradicts the retained callback; never infer this Abort from history.
            bool quiescent = !status.IsOnline || QueueReconciliationService.IsExplicitlyIdleOrTerminalState(status.State);
            if (abandoned)
            {
                await ApplyUnknownAsync(commandId, "Abort delivery was never recorded.", ct, quiescent ? probeEndpoint : null);
            }
            else if (!quiescent || !await RecordTerminalAsync(
                payload, completed: false, "Printer reported cancellation; Abort rejected.", probeEndpoint, ct, rejectedWithCancellation))
            {
                await ApplyUnknownAsync(commandId, "Retained cancellation could not be confirmed.", ct);
            }

            return;
        }

        if (abortAttempt is not null)
        {
            await ReconcileAbortAsync(commandId, payload, abortAttempt, durableAbort, status, probeEndpoint, ProbeChangedAsync, probe.Token, ct);
            return;
        }

        bool identityMatches = MatchesBackendIdentity(
            payload.BackendFileIdentity ?? payload.BackendIdentity,
            status);
        if (operation == BackendControlOperation.Pause &&
            IsPausedState(status.State) &&
            identityMatches)
        {
            await ApplyAcceptedAsync(commandId, payload, ct, probeSource: probeEndpoint);
            return;
        }

        if (operation == BackendControlOperation.Resume &&
            IsPrintingState(status.State) &&
            identityMatches)
        {
            await ApplyAcceptedAsync(commandId, payload, ct, probeSource: probeEndpoint);
            return;
        }

        if (operation is BackendControlOperation.Cancel or
            BackendControlOperation.EmergencyStop &&
            !IsActiveState(status.State) &&
            !string.IsNullOrWhiteSpace(payload.BackendJobId))
        {
            HistoryJob history;
            try
            {
                history = await ProbeAsync(
                    (printers, token) => printers.GetHistoryJobAsync(payload.PrinterId, payload.BackendJobId, token),
                    probe.Token);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Exact absence is not proof that a response-lost control command ran.
                string reason = timeout.IsCancellationRequested ? "Backend control probe timed out." : "Exact history could not be confirmed.";
                await ApplyUnknownAsync(commandId, reason, ct);
                return;
            }

            if (IsCancelledHistoryState(history.Status))
            {
                await ApplyAcceptedAsync(commandId, payload, ct, probeSource: probeEndpoint);
                return;
            }

            if (IsCompletedHistoryState(history.Status))
            {
                await ApplyRejectedAsync(
                    commandId,
                    payload,
                    "control_not_applied",
                    "Exact backend history shows the print completed instead of being cancelled.",
                    ct,
                    probeEndpoint);
                return;
            }
        }

        await ApplyUnknownAsync(
            commandId,
            "Authoritative backend state does not yet prove the lifecycle command outcome.",
            ct);
    }

    private async Task<T> ProbeAsync<T>(Func<IPrintersService, CancellationToken, Task<T>> read, CancellationToken token)
    {
        // A provider that ignores cancellation can finish late. It owns its scope until
        // then, but only this waiter can use its result to settle a receipt.
        async Task<T> ReadAsync()
        {
            await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
            token.ThrowIfCancellationRequested();
            try
            {
                return await read(scope.ServiceProvider.GetRequiredService<IPrintersService>(), token);
            }
            catch (Exception ex) when (token.IsCancellationRequested && ex is not OperationCanceledException)
            {
                logger.LogDebug("Backend control probe ended with {ErrorType} after cancellation", ex.GetType().Name);
                throw new OperationCanceledException(token);
            }
        }

        T result = await ReadAsync().WaitAsync(token);
        token.ThrowIfCancellationRequested();
        return result;
    }

    private async Task ReconcileAbortAsync(
        Guid commandId, BackendControlPayload payload, QueueDispatchAttempt attempt, DurableAbortRejection? durableAbort,
        PrinterStatusDto status, ControlPrinterSnapshot probeSource,
        Func<Task<bool>> probeChangedAsync, CancellationToken probeToken, CancellationToken ct)
    {
        bool idle = status.IsOnline && QueueReconciliationService.IsExplicitlyIdleOrTerminalState(status.State);

        // Moonraker can stay online in print_stats.error. This permits a detail
        // probe, not a conclusion about absence or a cancellation by itself.
        bool error = status.IsOnline && string.Equals(status.State?.Trim(), "error", StringComparison.OrdinalIgnoreCase);
        if ((idle || error) && !string.IsNullOrWhiteSpace(payload.BackendJobId))
        {
            HistoryJob history;
            try
            {
                history = await ProbeAsync(
                    (printers, token) => printers.GetHistoryJobAsync(payload.PrinterId, payload.BackendJobId, token),
                    probeToken);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                if (probeToken.IsCancellationRequested)
                {
                    await ApplyUnknownAsync(commandId, "Backend control probe timed out.", ct);
                }
                else if (!await probeChangedAsync())
                {
                    await ApplyUnknownAsync(commandId, "Exact history could not be confirmed.", ct, idle ? probeSource : null);
                }

                return;
            }

            if (await probeChangedAsync())
            {
                return;
            }

            if (history.JobId == payload.BackendJobId && !string.IsNullOrWhiteSpace(history.Status) &&
                MatchesAbortOccurrence(attempt, history))
            {
                // Some exact-UID providers omit start_time. A supplied pre-claim timestamp
                // contradicts attribution even if the provider has recycled the same UID.
                BackendReconciliationOutcome outcome = QueueReconciliationService.ClassifyHistoryOutcome(
                    attempt, history, allowMissingStartTime: true);
                if (outcome == BackendReconciliationOutcome.CancelledOnBackend)
                {
                    await ApplyAcceptedAsync(commandId, payload, ct, history.StartTime, probeSource);
                    return;
                }

                if (outcome is BackendReconciliationOutcome.CompletedOnBackend or BackendReconciliationOutcome.FailedOnBackend &&
                    await RecordTerminalAsync(payload, outcome == BackendReconciliationOutcome.CompletedOnBackend, history.Status,
                        probeSource, ct, durableAbort: durableAbort, historyStart: history.StartTime))
                {
                    if (durableAbort is null)
                    {
                        await ApplyRejectedAsync(commandId, payload, "control_not_applied",
                            "Exact history shows a terminal result other than cancellation.", ct);
                    }

                    return;
                }
            }
        }

        // A live print contradicts a filename callback. Expire the observation for manual
        // review without disturbing that lease, even after the usual cancellation deadline.
        await ApplyUnknownAsync(commandId, "Exact history has not confirmed the Abort outcome.", ct,
            idle || !status.IsOnline ? probeSource : null);
    }

    private static bool MatchesAbortOccurrence(QueueDispatchAttempt attempt, HistoryJob history)
    {
        // OctoPrint uses the filename as the history ID. Only a seeded claim
        // captures the original provider start, at the importer's UTC-second precision.
        bool filenameId = history.JobId == history.Filename || history.JobId == attempt.BackendFileIdentity;
        if (attempt.StartPathKind != "ExternalControlOwnership" || attempt.ClaimedAtUtc <= DateTime.UnixEpoch ||
            history.StartTime.Equals(0d))
        {
            return !filenameId;
        }

        return (long)history.StartTime == AbortHistoryProtection.UnixSecond(attempt.ClaimedAtUtc);
    }

    private async Task<bool> RecordTerminalAsync(
        BackendControlPayload payload, bool completed, string reason, ControlPrinterSnapshot probeSource,
        CancellationToken ct, RetiringAbort? retiring = null, DurableAbortRejection? durableAbort = null,
        double? historyStart = null)
    {
        await using AsyncServiceScope scope = scopeFactory.CreateAsyncScope();
        IPrintJobCompletionService completion = scope.ServiceProvider.GetRequiredService<IPrintJobCompletionService>();
        var observation = new PrinterTerminalObservation(payload.BackendJobId, payload.AttemptId)
        {
            IsHistoryJobId = true,
            ProbeSource = probeSource,
            HistoryStart = historyStart,
            CancellationFallback = retiring,
            DurableAbort = durableAbort,
        };
        return completed
            ? await completion.MarkCurrentJobAsCompletedAsync(payload.PrinterId, reason, observation, ct)
            : await completion.MarkCurrentJobAsFailedAsync(payload.PrinterId, reason, observation, ct);
    }

    private static bool TryParseOperation(
        string value,
        out BackendControlOperation operation) =>
        Enum.TryParse(value, ignoreCase: true, out operation) &&
        Enum.IsDefined(operation);

    private static bool MatchesBackendIdentity(
        string? expected,
        PrinterStatusDto status)
    {
        if (string.IsNullOrWhiteSpace(expected))
        {
            return false;
        }

        string? actual = status.FileName ?? status.JobName;
        return !string.IsNullOrWhiteSpace(actual) &&
            string.Equals(
                Path.GetFileName(actual),
                Path.GetFileName(expected),
                StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPausedState(string? state) =>
        string.Equals(state?.Trim(), "paused", StringComparison.OrdinalIgnoreCase);

    private static bool IsPrintingState(string? state) =>
        state?.Trim() is { } value &&
        (value.Equals("printing", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("resuming", StringComparison.OrdinalIgnoreCase));

    private static bool IsActiveState(string? state) =>
        IsPrintingState(state) ||
        IsPausedState(state) ||
        string.Equals(state?.Trim(), "starting", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(state?.Trim(), "heating", StringComparison.OrdinalIgnoreCase);

    private static bool IsCancelledHistoryState(string? state) =>
        state?.Trim() is { } value &&
        (value.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("abort", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
         value.Contains("error", StringComparison.OrdinalIgnoreCase));

    private static bool IsCompletedHistoryState(string? state) =>
        state?.Trim() is { } value &&
        (value.Equals("completed", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("complete", StringComparison.OrdinalIgnoreCase) ||
         value.Equals("finished", StringComparison.OrdinalIgnoreCase));

    private static string QueueAuditOperation(string operation) =>
        operation switch
        {
            "pause" => QueueAuditOperations.JobPause,
            "resume" => QueueAuditOperations.JobResume,
            "abort" => QueueAuditOperations.JobAbort,
            _ => QueueAuditOperations.JobCancel,
        };

    private static void ClearPhysicalBarrier(PrinterDispatchState state)
    {
        state.PhysicalControlCommandId = null;
        state.PhysicalControlAttemptId = null;
        state.PhysicalControlOperation = null;
        state.PhysicalControlActorSubject = null;
        state.PhysicalControlStartedAtUtc = null;
        state.PhysicalControlRequiresReconciliation = false;
    }

    private static void ClearAcknowledgement(PrinterDispatchState state)
    {
        state.AcknowledgedJobId = null;
        state.AcknowledgedAtUtc = null;
        state.AcknowledgedBySubject = null;
        state.AcknowledgementIdempotencyKey = null;
        state.AcknowledgementExpiresAtUtc = null;
        state.AcknowledgedJobRowVersion = null;
        state.AcknowledgedQueueRevision = null;
        state.AcknowledgedPrinterConfigRevision = null;
    }

    // Recheck the receipt after backend reads: the attempt may have ended during I/O.
    private static bool ObservationLostFence(QueueDispatchOutbox command, PrinterDispatchState? state) =>
        command.EventType == ObservationEventType &&
        (state is null || state.ActiveJobId != command.AggregateId || state.ActiveDispatchAttemptId != command.AttemptId);

    // Losing the observation fence says nothing about the outcome of the physical command.
    internal static void SupersedeObservation(QueueDispatchOutbox observation, DateTime now)
    {
        observation.Status = QueueOutboxEventStatus.DeadLettered;
        observation.FailureCode = SupersededObservation;
        observation.LastError = "The dispatch attempt is no longer active; observation ended.";
        observation.CompletedAtUtc = now;
        observation.RetryAfterUtc = null;
    }

    private static bool MatchesControlOwner(PrinterDispatchState state, QueueDispatchOutbox command, BackendControlPayload payload) =>
        command.EventType == ObservationEventType ||
        (state.PhysicalControlCommandId == command.Id && state.PhysicalControlAttemptId == payload.AttemptId);

    internal sealed record BackendControlPayload(
        Guid JobId,
        Guid PrinterId,
        Guid? AttemptId,
        string? BackendJobId,
        string? BackendFileIdentity,
        string? BackendIdentity,
        string Operation,
        string ActorSubject,
        Guid? RequestedJobId = null,
        bool CancellationObserved = false);
}
