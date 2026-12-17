namespace Farm.Infrastructure.Services.Spoolman;

/// <summary>Orders local binding commits with central spool deletion within the API process.</summary>
public sealed class SpoolBindingMutationGate
{
    private readonly Dictionary<int, Entry> _entries = [];

    internal async Task<Lease> EnterAsync(int spoolId, CancellationToken ct)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(spoolId, out Entry? existing))
            {
                existing = new Entry();
                _entries.Add(spoolId, existing);
            }

            entry = existing;
            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new Lease(this, spoolId, entry);
        }
        catch (OperationCanceledException)
        {
            ReleaseReference(spoolId);
            throw;
        }
    }

    private void ReleaseReference(int spoolId)
    {
        lock (_entries)
        {
            Entry entry = _entries[spoolId];
            if (--entry.Users == 0)
            {
                _entries.Remove(spoolId);
                entry.Dispose();
            }
        }
    }

    internal sealed class Entry : IDisposable
    {
        internal SemaphoreSlim Semaphore { get; } = new(1, 1);

        internal int Users { get; set; }

        internal bool Deleted { get; set; }

        public void Dispose() => Semaphore.Dispose();
    }

    internal sealed class Lease(SpoolBindingMutationGate owner, int spoolId, Entry entry) : IDisposable
    {
        internal bool DeletedWhileWaiting => entry.Deleted;

        internal void MarkDeleted() => entry.Deleted = true;

        public void Dispose()
        {
            entry.Semaphore.Release();
            owner.ReleaseReference(spoolId);
        }
    }
}
