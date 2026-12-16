namespace Farm.Infrastructure.Services.Cameras;

/// <summary>
/// Serializes camera synchronization per printer so overlapping syncs (an explicit discover racing the
/// background timer or a connect event) cannot both create the same discovered camera. Register as a
/// singleton; syncs for different printers still run concurrently. A key is tracked only while a caller
/// holds or waits for it, so unknown or deleted IDs do not accumulate.
/// </summary>
public sealed class PrinterCameraSyncGate
{
    private readonly Dictionary<Guid, Entry> _entries = [];

    /// <summary>Process-wide gate used when none is supplied through dependency injection.</summary>
    public static PrinterCameraSyncGate Shared { get; } = new();

    /// <summary>Number of keys currently held or awaited.</summary>
    internal int Count
    {
        get
        {
            lock (_entries)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>Holders plus waiters for <paramref name="key"/>; zero once the key is no longer tracked.</summary>
    internal int ReferenceCount(Guid key)
    {
        lock (_entries)
        {
            return _entries.TryGetValue(key, out Entry? entry) ? entry.References : 0;
        }
    }

    /// <summary>Waits for exclusive sync access to the printer; dispose the result to release it.</summary>
    /// <param name="printerId">Printer being synchronized.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IDisposable> AcquireAsync(Guid printerId, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(printerId, out entry!))
            {
                entry = new Entry();
                _entries.Add(printerId, entry);
            }

            entry.References++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            Leave(printerId, entry);
            throw;
        }

        return new Releaser(this, printerId, entry);
    }

    private void Leave(Guid key, Entry entry)
    {
        lock (_entries)
        {
            // Acquirers join under this lock, so no one can still reach an entry whose count reaches zero.
            if (--entry.References == 0)
            {
                _entries.Remove(key);
                entry.Semaphore.Dispose();
            }
        }
    }

    private sealed class Entry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int References { get; set; }
    }

    private sealed class Releaser(PrinterCameraSyncGate gate, Guid key, Entry entry) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                entry.Semaphore.Release();
                gate.Leave(key, entry);
            }
        }
    }
}
