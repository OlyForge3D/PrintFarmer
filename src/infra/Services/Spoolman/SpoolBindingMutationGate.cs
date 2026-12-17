namespace Farm.Infrastructure.Services.Spoolman;

/// <summary>Orders local binding commits with central spool deletion within the API process.</summary>
public sealed class SpoolBindingMutationGate
{
    private readonly Dictionary<CanonicalSpoolIdentity, Entry> _entries = [];

    internal async Task<Lease?> EnterAsync(string? baseUrl, int spoolId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || spoolId <= 0)
        {
            return null;
        }

        var identity = new CanonicalSpoolIdentity(SpoolSourceKind.Central, baseUrl, spoolId);
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(identity, out Entry? existing))
            {
                existing = new Entry();
                _entries.Add(identity, existing);
            }

            entry = existing;
            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(ct).ConfigureAwait(false);
            return new Lease(this, identity, entry);
        }
        catch (OperationCanceledException)
        {
            ReleaseReference(identity);
            throw;
        }
    }

    private void ReleaseReference(CanonicalSpoolIdentity identity)
    {
        lock (_entries)
        {
            Entry entry = _entries[identity];
            if (--entry.Users == 0)
            {
                _entries.Remove(identity);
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

    internal sealed class Lease(SpoolBindingMutationGate owner, CanonicalSpoolIdentity identity, Entry entry) : IDisposable
    {
        internal bool DeletedWhileWaiting => entry.Deleted;

        internal void MarkDeleted() => entry.Deleted = true;

        public void Dispose()
        {
            entry.Semaphore.Release();
            owner.ReleaseReference(identity);
        }
    }
}
