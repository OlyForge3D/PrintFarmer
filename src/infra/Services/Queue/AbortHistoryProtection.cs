using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>Per-printer history exclusions, scoped to an active owner or a retired print occurrence.</summary>
public sealed class AbortHistoryProtection
{
    private readonly Dictionary<string, List<(long Min, long Max)>> _applied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Competing, long Claim)> _pending = new(StringComparer.Ordinal);
    private Guid? _pendingOwner;
    private (string Id, long Start)? _pendingLink;
    private readonly HashSet<string> _startlessAliases = new(StringComparer.Ordinal);
    private QueueDispatchAttempt? _redispatch;
    private string? _linkedId;
    private string? _jobName;
    private readonly HashSet<(string Id, long Start, bool Completed)> _earlyReports = [];
    private readonly Dictionary<string, string> _providerIds = new(StringComparer.Ordinal);

    public bool HasEarlyReports => _earlyReports.Count > 0;

    internal bool HasUnlinkedRedispatch => _redispatch is not null && string.IsNullOrWhiteSpace(_linkedId);

    internal HashSet<string> CreditsAwaitingStart { get; } = new(StringComparer.Ordinal);

    internal HashSet<(string Id, long Start, bool Completed)> CreditReports { get; } = [];

    public bool HasPendingCreditReport => CreditReports.Any(r => r.Completed && CreditsAwaitingStart.Contains(r.Id));

    public void RecordCreditReport(string id, long start, PrintJobStatus status)
    {
        if (start > 0 && status is PrintJobStatus.Printing or PrintJobStatus.Paused or PrintJobStatus.Completed)
        {
            CreditReports.Add((id, start, status == PrintJobStatus.Completed));
        }
    }

    internal bool UsesFileOccurrences { get; init; }

    // Keep the original provider identity for the locked recheck. A printer
    // filename may itself contain '@'; never infer a provider ID from a local key.
    public void RecordImportKey(string providerId, string importId)
    {
        if (providerId != importId)
        {
            _providerIds[importId] = providerId;
        }
    }

    internal string ProviderId(string importId) => _providerIds.GetValueOrDefault(importId, importId);

    public static string QualifiedId(string providerId, long second) => $"{providerId}@{second}";

    internal IEnumerable<string> LookupIds(string providerId, long second)
    {
        yield return providerId;
        if (UsesFileOccurrences && second > 0)
        {
            yield return QualifiedId(providerId, second);
        }
    }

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
            if ((!job.IsExternalPrint || job.WasSeededFromHistory) &&
                (string.IsNullOrWhiteSpace(id) || (originalStart > DateTime.UnixEpoch &&
                    job.ExternalJobId == QualifiedId(id, UnixSecond(originalStart.Value)))))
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

    internal void ProtectOwner(Guid jobId, string? linkedId, DateTime? linkedStart)
    {
        _pendingOwner = jobId;
        if (!string.IsNullOrWhiteSpace(linkedId))
        {
            _pending[linkedId] = (false, 0);
            if (UsesFileOccurrences && linkedStart > DateTime.UnixEpoch)
            {
                _pendingLink = (linkedId, UnixSecond(linkedStart.Value));
            }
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

    public bool DeferHistory(string id, string importId, string filename, long startSecond, PrintJobStatus status)
    {
        if (_redispatch is not { } owner)
        {
            return false;
        }

        bool active = status is PrintJobStatus.Printing or PrintJobStatus.Paused;
        if (!active && (_linkedId == importId || (_linkedId is not null && LookupIds(id, startSecond).Contains(_linkedId))))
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

    internal QueueDispatchAttempt? DeferredOwner => HasEarlyReports ? _redispatch : null;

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

    internal void ProtectStartlessAlias(string key, long start, IReadOnlySet<string> names)
    {
        // Recheck ordinally after the database collation match. Only protect
        // a name on this page, never use a suffix as authority for a control.
        string suffix = $"@{start}";
        if (!key.EndsWith(suffix, StringComparison.Ordinal))
        {
            return;
        }

        string name = key[..^suffix.Length];
        if (names.Contains(name))
        {
            _startlessAliases.Add(name);
        }
    }

    public bool IsPending(string providerId, long startSecond) =>
        (startSecond <= 0 && _pendingLink is { } link && link.Id == QualifiedId(providerId, link.Start)) ||
        LookupIds(providerId, startSecond).Any(id => IsPendingKey(id, startSecond));

    private bool IsPendingKey(string id, long startSecond) =>
        _pending.TryGetValue(id, out var pending) &&
        (!pending.Competing || startSecond <= 0 || startSecond >= pending.Claim);

    internal bool HasPendingKey(IReadOnlySet<string> ids) => _pending.Keys.Any(ids.Contains);

    public bool Protects(string providerId, long startSecond) =>
        IsPending(providerId, startSecond) || (startSecond <= 0 && _startlessAliases.Contains(providerId)) ||
        LookupIds(providerId, startSecond).Any(id =>
            _applied.TryGetValue(id, out var runs) &&
                (startSecond <= 0 || runs.Any(run => startSecond >= run.Min && startSecond <= run.Max)));

    internal bool Protects(PrintJob staged, string providerId, bool deleted)
    {
        long second = UnixSecond(staged.ActualStartTime ?? DateTime.UnixEpoch);
        string importId = staged.ExternalJobId!;
        return _pendingOwner == staged.Id ||
            DeferHistory(providerId, importId, staged.Name, second, staged.Status) ||
            (_redispatch?.PrintJobId == staged.Id && (deleted || !CanLink(staged.Id, providerId, second, staged.Status))) ||
            (!deleted && Protects(providerId, second));
    }

    internal static long UnixSecond(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
}
