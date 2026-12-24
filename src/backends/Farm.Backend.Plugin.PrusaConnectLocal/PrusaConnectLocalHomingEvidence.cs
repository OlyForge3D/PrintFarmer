using System.Collections.Concurrent;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// In-memory homing evidence for Prusa Connect Local devices, which publish no homed-axes state.
/// </summary>
/// <remarks>
/// An Accepted <c>core.command.home</c> sent by PrintFarmer is the only evidence. Acceptance arrives
/// while G28 is still running, so the axes stay pending until telemetry shows the printer busy and then
/// quiescent again; only then are they homed, for that device only, for at most <see cref="Lifetime"/>.
/// A home that finishes between two telemetry samples is never confirmed and leaves jogging disabled,
/// and starting any other motion abandons an unconfirmed home. A busy state re-published from the
/// cached device state, or a late quiescent delta read before G28 started, can still confirm a home
/// early; the firmware queues or refuses a jog sent meanwhile, and a failed home drops all evidence.
/// Evidence is dropped
/// when the device disconnects or reconnects (any capability-epoch change, or no epoch at all), enters
/// any state other than idle, ready, finished or stopped (a busy state is tolerated only while a motion
/// command PrintFarmer sent is in flight or within <see cref="CommandGrace"/> of one), when a home is
/// refused, cancelled, still pending or its delivery is unknown, and on process restart.
/// The store is per API process. With several API replicas, only the replica that sent the Home
/// holds its evidence; the others keep the jog controls disabled, and a busy state caused by another
/// replica's command drops what they hold unless it falls within their own attribution. Both fail closed.
/// Known residuals: PCL reports no motors-off or manual-move signal, so a stepper disable or a move
/// made at the printer is bounded only by the lifetime; a busy state the printer starts itself within
/// the grace of an own jog is attributed to that jog; and while streaming, a fast power cycle is only
/// seen at the next device read. The evidence only enables the interactive jog controls; it is never
/// verified-safety telemetry.
/// </remarks>
internal sealed class PrusaConnectLocalHomingEvidence(TimeProvider timeProvider)
{
    /// <summary>The longest any homing evidence is trusted.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    /// <summary>How long after an own motion command a busy printer is attributed to it.</summary>
    public static readonly TimeSpan CommandGrace = TimeSpan.FromMinutes(2);

    private static readonly char[] Axes = ['x', 'y', 'z'];

    private readonly ConcurrentDictionary<DeviceKey, Entry> _entries = new();

    /// <summary>The process-wide store shared by the client and the telemetry service.</summary>
    public static PrusaConnectLocalHomingEvidence Shared { get; } = new(TimeProvider.System);

    /// <summary>Captures the current evidence generation before a Home submission or replay snapshot.</summary>
    public object CaptureGeneration(Uri origin, Guid deviceId) =>
        _entries.GetOrAdd(new DeviceKey(origin, deviceId), static _ => Entry.Create()).Generation;

    /// <summary>Reads the generation if it already exists and has not been invalidated.</summary>
    public object? GetGeneration(Uri origin, Guid deviceId) =>
        _entries.TryGetValue(new DeviceKey(origin, deviceId), out Entry? entry) ? entry.Generation : null;

    /// <summary>
    /// Records the axes of an accepted Home as pending completion, only if no invalidation superseded
    /// the submission. Re-homed axes lose any earlier evidence until the new home completes.
    /// </summary>
    public void RecordHomeAccepted(Uri origin, Guid deviceId, string axes, object generation)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        var key = new DeviceKey(origin, deviceId);
        while (_entries.TryGetValue(key, out Entry? entry) && ReferenceEquals(entry.Generation, generation))
        {
            if (_entries.TryUpdate(key, entry.Home(axes, now), entry))
            {
                return;
            }
        }
    }

    /// <summary>Records an accepted motion command, so the busy state it causes keeps the evidence.</summary>
    public void RecordMotion(Uri origin, Guid deviceId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        _entries.AddOrUpdate(
            new DeviceKey(origin, deviceId),
            _ => Entry.Create() with { LastMotionUtc = now },
            (_, existing) => existing with { LastMotionUtc = now });
    }

    /// <summary>
    /// Starts attributing a busy state to a motion command about to be sent, keeping the current
    /// generation, and returns that generation. Pair with <see cref="EndMotion"/>. Any unconfirmed
    /// Home is abandoned, because the busy cycle that follows may belong to this command instead.
    /// </summary>
    public object BeginMotion(Uri origin, Guid deviceId) =>
        _entries.AddOrUpdate(
            new DeviceKey(origin, deviceId),
            static _ => Entry.Create() with { InFlightMotions = 1 },
            static (_, existing) => existing with
            {
                InFlightMotions = existing.InFlightMotions + 1,
                PendingAxes = null,
                PendingSawBusy = false,
            }).Generation;

    /// <summary>
    /// Ends the attribution started by <see cref="BeginMotion"/>; a no-op when the evidence was
    /// invalidated meanwhile, since the replacement generation never counted this command.
    /// </summary>
    public void EndMotion(Uri origin, Guid deviceId, object generation)
    {
        var key = new DeviceKey(origin, deviceId);
        while (_entries.TryGetValue(key, out Entry? entry) &&
            ReferenceEquals(entry.Generation, generation) &&
            entry.InFlightMotions > 0)
        {
            if (_entries.TryUpdate(key, entry with { InFlightMotions = entry.InFlightMotions - 1 }, entry))
            {
                return;
            }
        }
    }

    /// <summary>Drops all evidence for the device.</summary>
    public void Invalidate(Uri origin, Guid deviceId) => _entries.TryRemove(new DeviceKey(origin, deviceId), out _);

    /// <summary>
    /// Drops the evidence unless <paramref name="mappedState"/> is idle, ready, finished or stopped,
    /// or busy while an own motion command is in flight or within <see cref="CommandGrace"/> of one.
    /// </summary>
    /// <param name="origin">The server origin.</param>
    /// <param name="deviceId">The device.</param>
    /// <param name="mappedState">The lowercase mapped device state; null when unknown.</param>
    public void ObserveState(Uri origin, Guid deviceId, string? mappedState)
    {
        var key = new DeviceKey(origin, deviceId);

        // A concurrent update can replace the entry between the read and the conditional write,
        // so re-decide against the current entry until the write succeeds or nothing changes.
        while (_entries.TryGetValue(key, out Entry? entry))
        {
            bool quiescent = mappedState is "idle" or "ready" or "finished" or "stopped";
            bool explainedBusy = mappedState == "busy" && (entry.InFlightMotions > 0 ||
                (entry.LastMotionUtc is { } motion && timeProvider.GetUtcNow() - motion <= CommandGrace));
            if (!quiescent && !explainedBusy)
            {
                if (_entries.TryRemove(new KeyValuePair<DeviceKey, Entry>(key, entry)))
                {
                    return;
                }

                continue;
            }

            Entry next = entry.PendingAxes is null ? entry
                : explainedBusy ? entry with { PendingSawBusy = true }
                : entry.PendingSawBusy ? entry.CompleteHome(timeProvider.GetUtcNow())
                : entry;
            if (next.Equals(entry) || _entries.TryUpdate(key, next, entry))
            {
                return;
            }
        }
    }

    /// <summary>The axes with live evidence in <c>xyz</c> order, or null when none.</summary>
    public string? GetHomedAxes(Uri origin, Guid deviceId, object? generation = null)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        if (!_entries.TryGetValue(new DeviceKey(origin, deviceId), out Entry? entry) ||
            (generation is not null && !ReferenceEquals(entry.Generation, generation)))
        {
            return null;
        }

        string axes = string.Concat(Axes.Where(axis =>
            entry.HomedUtc.TryGetValue(axis, out DateTimeOffset homed) && now - homed < Lifetime));
        return axes.Length == 0 ? null : axes;
    }

    private readonly record struct DeviceKey(Uri Origin, Guid DeviceId);

    private sealed record Entry(
        object Generation,
        Dictionary<char, DateTimeOffset> HomedUtc,
        DateTimeOffset? LastMotionUtc,
        int InFlightMotions = 0,
        string? PendingAxes = null,
        bool PendingSawBusy = false)
    {
        public static Entry Create() => new(new object(), new Dictionary<char, DateTimeOffset>(), null);

        public Entry Home(string axes, DateTimeOffset now)
        {
            string accepted = string.Concat(axes.ToLowerInvariant().Where(Axes.Contains).Distinct());
            var homed = new Dictionary<char, DateTimeOffset>(HomedUtc);
            foreach (char axis in accepted)
            {
                homed.Remove(axis);
            }

            // Only this Home's own busy cycle may confirm its axes; earlier unconfirmed axes stay unhomed.
            string pending = string.Concat(Axes.Where(accepted.Contains));

            // Homing moves the toolhead, so the busy state it causes is attributed to it.
            return this with { HomedUtc = homed, LastMotionUtc = now, PendingAxes = pending, PendingSawBusy = false };
        }

        public Entry CompleteHome(DateTimeOffset now)
        {
            var homed = new Dictionary<char, DateTimeOffset>(HomedUtc);
            foreach (char axis in PendingAxes ?? string.Empty)
            {
                homed[axis] = now;
            }

            return this with { HomedUtc = homed, PendingAxes = null, PendingSawBusy = false };
        }
    }
}
