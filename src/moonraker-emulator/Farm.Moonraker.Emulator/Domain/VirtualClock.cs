namespace Farm.Moonraker.Emulator.Domain;

/// <summary>
/// A deterministic, per-printer virtual clock. Time only moves when explicitly
/// advanced (via the control API) or, optionally, by a slow background ticker when
/// <see cref="Options.EmulatorOptions.TimeScale"/> is greater than zero. This keeps
/// contract tests reproducible: with the default TimeScale of 0, <see cref="UtcNow"/>
/// never changes on its own.
/// </summary>
public sealed class VirtualClock
{
    private static readonly DateTimeOffset Epoch = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly object _gate = new();
    private readonly TimeProvider _eventTimeProvider;
    private readonly long _startTimestamp;
    private double _manualOffsetSeconds;
    private double _autoOffsetSeconds;
    private long _lastElapsedMilliseconds;
    private long _lastSimulationMilliseconds;
    private long _eventMilliseconds = Epoch.ToUnixTimeMilliseconds();

    public VirtualClock(TimeProvider? eventTimeProvider = null)
    {
        _eventTimeProvider = eventTimeProvider ?? TimeProvider.System;
        _startTimestamp = _eventTimeProvider.GetTimestamp();
    }

    /// <summary>The latest Moonraker event time in seconds, distinct from resettable simulation time.</summary>
    public double EventTime
    {
        get
        {
            lock (_gate)
            {
                return ReadEventTime(requireNewTimestamp: false);
            }
        }
    }

    /// <summary>Assigns a strictly newer timestamp to a subscription frame, even when simulation is frozen.</summary>
    public double NextEventTime()
    {
        lock (_gate)
        {
            return ReadEventTime(requireNewTimestamp: true);
        }
    }

    private double ReadEventTime(bool requireNewTimestamp)
    {
        long elapsedMilliseconds = _eventTimeProvider.GetElapsedTime(_startTimestamp).Ticks / TimeSpan.TicksPerMillisecond;
        long simulationMilliseconds = (long)Math.Floor((_manualOffsetSeconds + _autoOffsetSeconds) * 1000);

        // A virtual jump can add elapsed time, but must not hide real time between later frames.
        long elapsed = Math.Max(elapsedMilliseconds - _lastElapsedMilliseconds, simulationMilliseconds - _lastSimulationMilliseconds);
        _eventMilliseconds += Math.Max(elapsed, requireNewTimestamp ? 1 : 0);
        _lastElapsedMilliseconds = elapsedMilliseconds;
        _lastSimulationMilliseconds = simulationMilliseconds;
        return _eventMilliseconds / 1000.0;
    }

    /// <summary>The current deterministic virtual time.</summary>
    public DateTimeOffset UtcNow
    {
        get
        {
            lock (_gate)
            {
                return Epoch.AddSeconds(_manualOffsetSeconds + _autoOffsetSeconds);
            }
        }
    }

    /// <summary>Advances the virtual clock by an explicit amount (used by tests and the control API).</summary>
    public void Advance(TimeSpan delta)
    {
        lock (_gate)
        {
            _manualOffsetSeconds += delta.TotalSeconds;
        }
    }

    /// <summary>Advances the virtual clock via the background auto-tick (real-elapsed-seconds * TimeScale).</summary>
    public void AutoAdvance(double seconds)
    {
        lock (_gate)
        {
            _autoOffsetSeconds += seconds;
        }
    }

    /// <summary>Resets the virtual clock back to the fixed epoch.</summary>
    public void Reset()
    {
        lock (_gate)
        {
            ReadEventTime(requireNewTimestamp: false);
            _manualOffsetSeconds = 0;
            _autoOffsetSeconds = 0;
            _lastSimulationMilliseconds = 0;
        }
    }
}
