namespace Farm.Infrastructure.Services.Spoolman;

/// <summary>Orders local binding commits with central spool deletion within the API process.</summary>
public sealed class SpoolBindingMutationGate
{
    // Toolheads persist only the numeric ID. Serialize writes for that ID across
    // source changes, but reject queued binds only for the source that was deleted.
    private readonly Dictionary<int, Entry> _entries = [];

    internal async Task<Lease?> EnterAsync(string? baseUrl, int spoolId, CancellationToken ct)
    {
        if (spoolId <= 0)
        {
            return null;
        }

        string? source = NormalizeSource(baseUrl);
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
            return new Lease(this, spoolId, source, entry);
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

        internal HashSet<string> DeletedSources { get; } = new(StringComparer.Ordinal);

        public void Dispose() => Semaphore.Dispose();
    }

    internal sealed class Lease(SpoolBindingMutationGate owner, int spoolId, string? source, Entry entry) : IDisposable
    {
        internal bool DeletedWhileWaiting => Source is { } boundSource && entry.DeletedSources.Contains(boundSource);

        internal string? Source { get; set; } = source;

        internal void MarkDeleted() => entry.DeletedSources.Add(Source ?? throw new InvalidOperationException("A deleted spool requires a source."));

        public void Dispose()
        {
            entry.Semaphore.Release();
            owner.ReleaseReference(spoolId);
        }
    }

    internal static string? NormalizeSource(string? baseUrl) => string.IsNullOrWhiteSpace(baseUrl)
        ? null
        : CanonicalSpoolIdentity.NormalizeSourceIdentity(baseUrl);
}
