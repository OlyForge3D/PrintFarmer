using Farm.Infrastructure.Domain;

namespace Farm.Infrastructure.Services.Queue;

/// <summary>Per-printer history exclusions, scoped to an active owner or an aborted print occurrence.</summary>
public sealed class AbortHistoryProtection
{
    private readonly Dictionary<string, List<(long Min, long Max)>> _applied = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Competing, long Claim)> _pending = new(StringComparer.Ordinal);
    private Guid? _pendingOwner;

    internal void ProtectDisconnectedOwner(Guid jobId, string? linkedId)
    {
        _pendingOwner = jobId;
        if (!string.IsNullOrWhiteSpace(linkedId))
        {
            _pending[linkedId] = (false, 0);
        }
    }

    internal void ProtectPending(QueueDispatchAttempt attempt, bool competing)
    {
        // Even without a UID, the importer's file/time match can target the active Starting job.
        _pendingOwner = attempt.PrintJobId;
        if (!string.IsNullOrWhiteSpace(attempt.BackendJobId))
        {
            _pending[attempt.BackendJobId] = (competing, UnixSecond(attempt.ClaimedAtUtc));
        }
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

    internal bool Protects(PrintJob staged) =>
        _pendingOwner == staged.Id ||
        Protects(staged.ExternalJobId!, UnixSecond(staged.ActualStartTime ?? DateTime.UnixEpoch));

    internal static long UnixSecond(DateTime utc) =>
        new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
}
