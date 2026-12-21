using System.Collections.Concurrent;

namespace Farm.Backend.Plugin.PrusaConnectLocal;

/// <summary>
/// In-memory homing evidence for Prusa Connect Local devices, which publish no homed-axes state.
/// </summary>
/// <remarks>
/// An Accepted <c>core.command.home</c> sent by PrintFarmer is the only evidence: it records the
/// axes it homed, for that device only, for at most <see cref="Lifetime"/>. Evidence is dropped
/// when the device disconnects or reconnects (any capability-epoch change, or no epoch at all), enters
/// any state other than idle, ready, finished or stopped (a busy state is tolerated only within
/// <see cref="CommandGrace"/> of a motion command PrintFarmer sent), when a home is refused, cancelled
/// or its delivery is unknown, and on process restart.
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

    /// <summary>Records that the printer accepted a home of <paramref name="axes"/>.</summary>
    public void RecordHomed(Uri origin, Guid deviceId, string axes)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        _entries.AddOrUpdate(
            new DeviceKey(origin, deviceId),
            _ => Entry.Empty.Home(axes, now),
            (_, existing) => existing.Home(axes, now));
    }

    /// <summary>Records an accepted motion command, so the busy state it causes keeps the evidence.</summary>
    public void RecordMotion(Uri origin, Guid deviceId)
    {
        DateTimeOffset now = timeProvider.GetUtcNow();
        _entries.AddOrUpdate(
            new DeviceKey(origin, deviceId),
            _ => Entry.Empty with { LastMotionUtc = now },
            (_, existing) => existing with { LastMotionUtc = now });
    }

    /// <summary>Drops all evidence for the device.</summary>
    public void Invalidate(Uri origin, Guid deviceId) => _entries.TryRemove(new DeviceKey(origin, deviceId), out _);

    /// <summary>
    /// Drops the evidence unless <paramref name="mappedState"/> is idle, ready, finished or stopped,
    /// or busy within <see cref="CommandGrace"/> of an own motion command.
    /// </summary>
    /// <param name="origin">The server origin.</param>
    /// <param name="deviceId">The device.</param>
    /// <param name="mappedState">The lowercase mapped device state; null when unknown.</param>
    public void ObserveState(Uri origin, Guid deviceId, string? mappedState)
    {
        var key = new DeviceKey(origin, deviceId);
        if (!_entries.TryGetValue(key, out Entry? entry))
        {
            return;
        }

        bool keep = mappedState switch
        {
            "idle" or "ready" or "finished" or "stopped" => true,
            "busy" => entry.LastMotionUtc is { } motion && timeProvider.GetUtcNow() - motion <= CommandGrace,
            _ => false,
        };
        if (!keep)
        {
            _entries.TryRemove(key, out _);
        }
    }

    /// <summary>The axes with live evidence in <c>xyz</c> order, or null when none.</summary>
    public string? GetHomedAxes(Uri origin, Guid deviceId)
    {
        if (!_entries.TryGetValue(new DeviceKey(origin, deviceId), out Entry? entry))
        {
            return null;
        }

        DateTimeOffset now = timeProvider.GetUtcNow();
        string axes = string.Concat(Axes.Where(axis =>
            entry.HomedUtc.TryGetValue(axis, out DateTimeOffset homed) && now - homed < Lifetime));
        return axes.Length == 0 ? null : axes;
    }

    private readonly record struct DeviceKey(Uri Origin, Guid DeviceId);

    private sealed record Entry(IReadOnlyDictionary<char, DateTimeOffset> HomedUtc, DateTimeOffset? LastMotionUtc)
    {
        public static Entry Empty { get; } = new(new Dictionary<char, DateTimeOffset>(), null);

        public Entry Home(string axes, DateTimeOffset now)
        {
            var homed = new Dictionary<char, DateTimeOffset>(HomedUtc);
            foreach (char axis in axes.ToLowerInvariant().Where(Axes.Contains))
            {
                homed[axis] = now;
            }

            // Homing moves the toolhead, so the busy state it causes is attributed to it.
            return new Entry(homed, now);
        }
    }
}
