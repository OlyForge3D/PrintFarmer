using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>Per-printer history exclusions, scoped to an active owner or a retired print occurrence.</summary>
public sealed class AbortHistoryProtection
{
    private readonly Dictionary<string, List<(long Min, long Max)>> _applied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Competing, long Claim)> _pending = new(StringComparer.Ordinal);
    private Guid? _pendingOwner;
    private QueueDispatchAttempt? _redispatch;
    private string? _linkedId;
    private string? _jobName;
    private readonly HashSet<(string Id, long Start, bool Completed)> _earlyReports = [];

    public bool HasEarlyReports => _earlyReports.Count > 0;

    internal static void RetireOccurrence(
        JobStateHistory transition, PrintJob job, QueueDispatchAttempt attempt, DateTime? originalStart,
        double? historyStart, string? endpointHash)
    {
        transition.RetiredPrinterId = attempt.PrinterId;
        string? id = attempt.BackendJobId;
        long? start = historyStart is > 0 ? (long)historyStart.Value : null;
        if (job.SourcePrinterId == attempt.PrinterId && !string.IsNullOrWhiteSpace(job.ExternalJobId))
        {
            // Import can link a dispatched job even when Start returned no UID. This is
            // an import key only, never a provider lookup ID or evidence for sending.
            if (string.IsNullOrWhiteSpace(id) && (!job.IsExternalPrint || job.WasSeededFromHistory))
            {
                id = job.ExternalJobId;
            }

            if (id == job.ExternalJobId && originalStart > DateTime.UnixEpoch)
            {
                start ??= UnixSecond(originalStart.Value);
            }
        }

        ReleaseImportLink(job, attempt.PrinterId);
        if (!string.IsNullOrWhiteSpace(id))
        {
            long claim = UnixSecond(attempt.ClaimedAtUtc);
            transition.RetiredBackendJobId = id;
            transition.RetiredEndpointHash = endpointHash;
            transition.RetiredLegacyPrinterRevision = endpointHash is null ? attempt.LegacyControlPrinterRevision : null;
            transition.RetiredStartMin = start ?? claim;
            transition.RetiredStartMax = start ?? Math.Max(claim, UnixSecond(transition.TransitionedAtUtc));
        }
    }

    private static void ReleaseImportLink(PrintJob job, Guid printerId)
    {
        if (job.SourcePrinterId == printerId)
        {
            job.ExternalJobId = null;
            if (!job.IsExternalPrint && !job.WasSeededFromHistory)
            {
                // Native matching requires both keys empty. The retirement guards the old copy.
                job.SourcePrinterId = null;
            }
        }
    }

    internal void ProtectOwner(Guid jobId, string? linkedId)
    {
        _pendingOwner = jobId;
        if (!string.IsNullOrWhiteSpace(linkedId))
        {
            _pending[linkedId] = (false, 0);
        }
    }

    internal void ProtectPending(QueueDispatchAttempt attempt, bool competing)
    {
        if (!string.IsNullOrWhiteSpace(attempt.BackendJobId))
        {
            _pending[attempt.BackendJobId] = (competing, UnixSecond(attempt.ClaimedAtUtc));
        }
    }

    internal void ProtectRedispatch(QueueDispatchAttempt attempt, string? linkedId, string jobName)
    {
        _redispatch = attempt;
        _linkedId = linkedId;
        _jobName = jobName;
    }

    public bool DeferHistory(string id, string filename, long startSecond, PrintJobStatus status)
    {
        if (_redispatch is not { } owner)
        {
            return false;
        }

        bool active = status is PrintJobStatus.Printing or PrintJobStatus.Paused;
        if (!active && _linkedId == id)
        {
            return true;
        }

        if (startSecond > 0 && startSecond < UnixSecond(owner.ClaimedAtUtc))
        {
            return false;
        }

        if (active && owner.Outcome == DispatchAttemptOutcome.Accepted)
        {
            return false;
        }

        // Start can be observed before acceptance, or a short print can finish
        // before the first active link. Revisit rather than create a second job.
        bool defer = !string.IsNullOrWhiteSpace(owner.BackendJobId)
            ? owner.BackendJobId == id
            : string.IsNullOrWhiteSpace(_linkedId) && !string.IsNullOrWhiteSpace(filename) &&
                (_jobName == Path.GetFileName(filename) || _jobName == Path.GetFileNameWithoutExtension(filename) ||
                    QueueReconciliationService.MatchesPersistedIdentity(owner, filename));
        bool completed = status == PrintJobStatus.Completed;
        if (defer && (active || completed) && startSecond > 0 && id.Length <= 512 &&
            _earlyReports.Count(r => r.Completed == completed) < 2)
        {
            _earlyReports.Add((id, startSecond, completed));
        }

        return defer;
    }

    internal IReadOnlyCollection<(string Id, long Start, bool Completed)> EarlyReports => _earlyReports;

    internal QueueDispatchAttempt? ConfirmImportOwner(AbortHistoryProtection current)
    {
        return HasEarlyReports && current._redispatch is { } owner && owner.Id == _redispatch?.Id &&
            string.IsNullOrWhiteSpace(current._linkedId)
            ? owner : null;
    }

    // Once retirement frees both keys, the filename/time heuristic must not link a
    // different occurrence to this active copy, even during seeded-duplicate repair.
    public bool CanLink(Guid jobId, string id, long startSecond, PrintJobStatus status)
    {
        if (_redispatch is not { } owner || owner.PrintJobId != jobId)
        {
            return true;
        }

        // A provider without a Start UID can still link an active report for
        // display. Its filename/time match cannot settle the owner.
        return owner.Outcome == DispatchAttemptOutcome.Accepted && startSecond >= UnixSecond(owner.ClaimedAtUtc) &&
            status is PrintJobStatus.Printing or PrintJobStatus.Paused &&
            (string.IsNullOrWhiteSpace(owner.BackendJobId) || owner.BackendJobId == id);
    }

    internal void ProtectApplied(string id, long min, long max)
    {
        if (!_applied.TryGetValue(id, out var runs))
        {
            runs = [];
            _applied.Add(id, runs);
        }

        runs.Add((min, max));
    }

    public bool IsPending(string id, long startSecond) =>
        _pending.TryGetValue(id, out var pending) &&
        (!pending.Competing || startSecond <= 0 || startSecond >= pending.Claim);

    internal bool HasPendingKey(IReadOnlySet<string> ids) => _pending.Keys.Any(ids.Contains);

    public bool Protects(string id, long startSecond) =>
        IsPending(id, startSecond) || (_applied.TryGetValue(id, out var runs) &&
            (startSecond <= 0 || runs.Any(run => startSecond >= run.Min && startSecond <= run.Max)));

    internal bool Protects(PrintJob staged, bool deleted) =>
        _pendingOwner == staged.Id ||
        DeferHistory(
            staged.ExternalJobId!, staged.Name, UnixSecond(staged.ActualStartTime ?? DateTime.UnixEpoch),
            staged.Status) ||
        (_redispatch?.PrintJobId == staged.Id && (deleted ||
            !CanLink(staged.Id, staged.ExternalJobId!, UnixSecond(staged.ActualStartTime ?? DateTime.UnixEpoch), staged.Status))) ||
        (!deleted && Protects(staged.ExternalJobId!, UnixSecond(staged.ActualStartTime ?? DateTime.UnixEpoch)));

    internal static long UnixSecond(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
}
