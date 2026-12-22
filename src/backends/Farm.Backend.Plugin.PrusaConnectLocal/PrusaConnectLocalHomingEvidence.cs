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

    /// <summary>Captures the current evidence generation before a Home submission or replay snapshot.</summary>
    public object CaptureGeneration(Uri origin, Guid deviceId) =>
        _entries.GetOrAdd(new DeviceKey(origin, deviceId), static _ => Entry.Create()).Generation;

    /// <summary>Reads the generation if it already exists and has not been invalidated.</summary>
    public object? GetGeneration(Uri origin, Guid deviceId) =>
        _entries.TryGetValue(new DeviceKey(origin, deviceId), out Entry? entry) ? entry.Generation : null;

    /// <summary>Records accepted axes only if no invalidation superseded the Home submission.</summary>
    public void RecordHomed(Uri origin, Guid deviceId, string axes, object generation)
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
            _entries.TryRemove(new KeyValuePair<DeviceKey, Entry>(key, entry));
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

    private sealed record Entry(object Generation, IReadOnlyDictionary<char, DateTimeOffset> HomedUtc, DateTimeOffset? LastMotionUtc)
    {
        public static Entry Create() => new(new object(), new Dictionary<char, DateTimeOffset>(), null);

        public Entry Home(string axes, DateTimeOffset now)
        {
            var homed = new Dictionary<char, DateTimeOffset>(HomedUtc);
            foreach (char axis in axes.ToLowerInvariant().Where(Axes.Contains))
            {
                homed[axis] = now;
            }

            // Homing moves the toolhead, so the busy state it causes is attributed to it.
            return new Entry(Generation, homed, now);
        }
    }
}
