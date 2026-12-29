namespace Eve.Services.Space;

internal sealed class EntityGates
{
    private readonly Dictionary<long, Entry> _entries = new();

    private sealed class Entry
    {
        public readonly SemaphoreSlim Semaphore = new(1, 1);
        public int Users;
    }

    internal int Count
    {
        get { lock (_entries) return _entries.Count; }
    }

    public async Task<IDisposable> EnterAsync(long id, CancellationToken token)
    {
        Entry entry;
        lock (_entries)
        {
            if (!_entries.TryGetValue(id, out entry!))
                _entries.Add(id, entry = new Entry());
            entry.Users++;
        }
        try
        {
            await entry.Semaphore.WaitAsync(token).ConfigureAwait(false);
            return new Lease(this, id, entry);
        }
        catch
        {
            RemoveUser(id, entry, release: false);
            throw;
        }
    }

    private void RemoveUser(long id, Entry entry, bool release)
    {
        lock (_entries)
        {
            if (release) entry.Semaphore.Release();
            if (--entry.Users == 0) _entries.Remove(id);
        }
    }

    private sealed class Lease(EntityGates owner, long id, Entry entry) : IDisposable
    {
        private EntityGates? _owner = owner;

        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.RemoveUser(id, entry, release: true);
    }
}
