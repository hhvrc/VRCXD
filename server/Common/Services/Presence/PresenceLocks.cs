namespace VRCX.Common.Services.Presence;

/// <summary>
/// One writer at a time per user for presence. Presence belongs to the user, not to an account,
/// but every account that has them as a friend is told the same thing by VRChat at the same
/// moment, each on its own pipeline and in its own unit of work. A unit of work reads the user's
/// presence from the cache, decides whether what it was told is a change, and only writes the
/// cache after its presence_events row is committed; two of them side by side both read the old
/// presence and both store the row (and both announce it). Whoever is about to read and then
/// write a user's presence holds that user's lock until its save has flushed the cache, so the
/// second one reads what the first wrote and finds nothing new.
/// <para>
/// The locks are in this process's memory. That is enough while one server process ingests (the
/// deployment this server has); two processes writing presence would need a lock both can see,
/// such as a Postgres advisory lock.
/// </para>
/// </summary>
public sealed class PresenceLocks
{
    private sealed class Entry
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        /// <summary>Under the dictionary's lock: holders and waiters. The entry is dropped at zero.</summary>
        public int Users;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    /// <summary>How many users have a lock held or waited for, for tests.</summary>
    public int Count
    {
        get { lock (_entries) return _entries.Count; }
    }

    /// <summary>
    /// Waits for every one of these users' locks and returns what releases them. They are taken in
    /// one order (by id) whoever asks, so two callers with users in common cannot wait on each
    /// other; a caller must therefore take all it needs in one call, never one inside another.
    /// </summary>
    public async Task<IDisposable> AcquireAsync(IEnumerable<string?> userIds, CancellationToken ct)
    {
        var ids = userIds.Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var entries = new Entry[ids.Length];
        lock (_entries)
        {
            for (var i = 0; i < ids.Length; i++)
            {
                if (!_entries.TryGetValue(ids[i], out var entry)) _entries[ids[i]] = entry = new Entry();
                entry.Users++;
                entries[i] = entry;
            }
        }
        var held = new Held(this, ids, entries);
        try
        {
            foreach (var entry in entries)
            {
                await entry.Gate.WaitAsync(ct);
                held.Taken++;
            }
        }
        catch
        {
            held.Dispose();
            throw;
        }
        return held;
    }

    private sealed class Held(PresenceLocks locks, string[] ids, Entry[] entries) : IDisposable
    {
        public int Taken;
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            for (var i = 0; i < Taken; i++) entries[i].Gate.Release();
            lock (locks._entries)
            {
                for (var i = 0; i < ids.Length; i++)
                    if (--entries[i].Users == 0) locks._entries.Remove(ids[i]);
            }
        }
    }
}
