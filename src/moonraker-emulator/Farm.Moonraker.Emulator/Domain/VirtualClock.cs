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
    private double _manualOffsetSeconds;
    private double _autoOffsetSeconds;
    private long _eventEpochMilliseconds = Epoch.ToUnixTimeMilliseconds();
    private long _lastEventMilliseconds;

    private long EventClockMilliseconds =>
        _eventEpochMilliseconds + (long)Math.Floor((_manualOffsetSeconds + _autoOffsetSeconds) * 1000);

    /// <summary>The latest Moonraker event time in seconds, distinct from resettable simulation time.</summary>
    public double EventTime
    {
        get
        {
            lock (_gate)
            {
                _lastEventMilliseconds = Math.Max(EventClockMilliseconds, _lastEventMilliseconds);
                return _lastEventMilliseconds / 1000.0;
            }
        }
    }

    /// <summary>Assigns a strictly newer timestamp to a subscription frame, even when simulation is frozen.</summary>
    public double NextEventTime()
    {
        lock (_gate)
        {
            long eventMilliseconds = EventClockMilliseconds;
            _lastEventMilliseconds = Math.Max(eventMilliseconds, _lastEventMilliseconds + 1);
            _eventEpochMilliseconds += _lastEventMilliseconds - eventMilliseconds;
            return _lastEventMilliseconds / 1000.0;
        }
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
            _eventEpochMilliseconds = Math.Max(EventClockMilliseconds, _lastEventMilliseconds);
            _manualOffsetSeconds = 0;
            _autoOffsetSeconds = 0;
        }
    }
}
