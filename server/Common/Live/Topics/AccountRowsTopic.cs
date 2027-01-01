using Google.Protobuf;

namespace VRCX.Common.Live.Topics;

/// <summary>
/// A topic whose state is a set of rows per account, each with a key, streamed as whole-row upserts
/// and removals: what a list endpoint returns, kept current.
/// <para>
/// Every account with subscribers has one feed: the rows last sent, shared by all of that account's
/// subscriptions. The feature's writer says which keys changed (<see cref="Changed"/>); the feed
/// waits <see cref="CoalesceWindow"/>, reads just those rows again and sends what differs from what
/// it sent before. So a burst for one row is one delta, a change nobody can see is none, and a new
/// subscriber's snapshot is the feed's rows, which the deltas after it are the change from.
/// </para>
/// <para>
/// A change can also be to something several accounts' rows show. When it is what the rows are
/// keyed by (a user who is a friend of several accounts), <see cref="ChangedAnywhere"/> wakes only
/// the feeds that sent such a row; when it is not, <see cref="ChangedWhere"/> has every feed look.
/// </para>
/// </summary>
public abstract class AccountRowsTopic<TRow>(ILogger logger) : ILiveTopic where TRow : class, IMessage<TRow>
{
    public static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>How long changes for an account are gathered before they are sent as one delta.</summary>
    /// <remarks>Settable so tests can widen it to prove coalescing.</remarks>
    public TimeSpan CoalesceWindow { get; set; } = DefaultCoalesceWindow;

    /// <summary>Tests can hold a window open across a burst regardless of database latency.</summary>
    public Func<TimeSpan, Task> DelayAsync { get; set; } = Task.Delay;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);

    public abstract string Name { get; }
    public bool AccountScoped => true;

    /// <summary>Accounts with a feed (someone subscribed), for tests.</summary>
    public int FeedCount
    {
        get { lock (_gate) return _feeds.Count; }
    }

    /// <summary>What identifies a row within its account.</summary>
    protected abstract string KeyOf(TRow row);

    /// <summary>
    /// The account's rows: all of the topic's state when <paramref name="keys"/> is null, else just
    /// those of them that still belong to it. A key that is asked for and not returned is removed.
    /// </summary>
    protected abstract Task<List<TRow>> ReadAsync(string accountId, IReadOnlyCollection<string>? keys, CancellationToken ct);

    /// <summary>The snapshot for these rows, in the topic's order.</summary>
    protected abstract TopicSnapshot ToSnapshot(IReadOnlyCollection<TRow> rows);

    /// <summary>The delta for these changes; the upserts in the topic's order.</summary>
    protected abstract TopicDelta ToDelta(IReadOnlyCollection<TRow> upserts, IReadOnlyCollection<string> removedKeys);

    /// <summary>The snapshot when the topic also holds <see cref="HasExtra"/> state: <paramref name="extra"/> is a copy of it (null for none).</summary>
    protected virtual TopicSnapshot ToSnapshot(IReadOnlyCollection<TRow> rows, IMessage? extra) => ToSnapshot(rows);

    /// <summary>
    /// The delta when the topic marks rows (<see cref="Flag"/>) or holds <see cref="HasExtra"/> state:
    /// <paramref name="flagged"/> are the keys among the upserts that were flagged, and
    /// <paramref name="extra"/> is set when the extra state changed, with its new value.
    /// </summary>
    protected virtual TopicDelta ToDelta(IReadOnlyCollection<TRow> upserts, IReadOnlyCollection<string> removedKeys, IReadOnlySet<string> flagged, ExtraChange? extra) =>
        ToDelta(upserts, removedKeys);

    /// <summary>The new value of a topic's extra state; Value is null when it has none now.</summary>
    protected readonly record struct ExtraChange(IMessage? Value);

    /// <summary>
    /// Whether the topic holds one more value per account that the rows do not give (what the rows'
    /// window leaves out). It is read with the first rows (<see cref="ReadExtraAsync"/>), carried by
    /// the snapshot, and read again when a change may have moved it; a delta says so when it did.
    /// </summary>
    protected virtual bool HasExtra => false;

    /// <summary>The account's extra state; null for none.</summary>
    protected virtual Task<IMessage?> ReadExtraAsync(string accountId, CancellationToken ct) => Task.FromResult<IMessage?>(null);

    /// <summary>Whether a change to rows with these keys may have moved the extra state, so it is read again.</summary>
    protected virtual bool ExtraMayChange(IReadOnlyCollection<string> keys) => true;

    private static IMessage? Copy(IMessage? message) => message?.Descriptor.Parser.ParseFrom(message.ToByteArray());

    /// <summary>
    /// The rows the feed stops keeping, without a removal: for a topic whose state is the newest rows
    /// up to a cap, what newer rows pushed past it. The clients keep them until they subscribe again;
    /// a forgotten row that changes is read and sent again. None by default.
    /// </summary>
    protected virtual IEnumerable<string> Forget(IReadOnlyDictionary<string, TRow> rows) => [];

    public async Task<IDisposable> SubscribeAsync(string accountId, ITopicSink sink, CancellationToken ct)
    {
        Feed feed;
        lock (_gate)
        {
            if (!_feeds.TryGetValue(accountId, out feed!)) _feeds[accountId] = feed = new Feed(accountId);
            // Kept while this joins, so changes committed meanwhile are marked on it.
            feed.Joining++;
        }
        try
        {
            await feed.Gate.WaitAsync(ct);
            try
            {
                if (feed.Broken) throw new InvalidOperationException($"The {Name} feed failed while subscribing");
                if (feed.Rows is null)
                {
                    feed.Rows = (await ReadAsync(accountId, null, ct)).ToDictionary(KeyOf, StringComparer.Ordinal);
                    if (HasExtra) feed.Extra = await ReadExtraAsync(accountId, ct);
                    foreach (var key in Forget(feed.Rows).ToList()) feed.Rows.Remove(key);
                    lock (_gate) feed.Keys = feed.Rows.Keys.ToHashSet(StringComparer.Ordinal);
                }
                // Under the gate, and the sink joins only now: no delta can reach it before its
                // snapshot, and every delta after it is the change from these rows.
                sink.Snapshot(ToSnapshot(feed.Rows.Values.Select(r => r.Clone()).ToList(), Copy(feed.Extra)));
                lock (_gate) feed.Sinks.Add(sink);
            }
            finally { feed.Gate.Release(); }
        }
        finally
        {
            lock (_gate)
            {
                feed.Joining--;
                RemoveIfUnused(feed);
            }
        }
        return new Handle(this, feed, sink);
    }

    /// <summary>
    /// These rows of the account changed (committed); null when which ones is not known, and then
    /// all of them are read again. Nothing happens for an account nobody is subscribed to.
    /// </summary>
    public void Changed(string accountId, IReadOnlyCollection<string>? keys)
    {
        if (keys is { Count: 0 }) return;
        Feed? feed;
        lock (_gate) feed = _feeds.GetValueOrDefault(accountId);
        if (feed is not null) Mark(feed, keys);
    }

    /// <summary>
    /// Marks these rows of the account, which the account's next delta sends as upserts: that delta
    /// says they were flagged (<see cref="ToDelta(IReadOnlyCollection{TRow}, IReadOnlyCollection{string}, IReadOnlySet{string}, ExtraChange?)"/>),
    /// for a fact about how a row came that the row itself does not show. Called before the
    /// <see cref="Changed"/> that sends them. Nothing is kept for an account nobody is subscribed to.
    /// </summary>
    protected void Flag(string accountId, IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0) return;
        Feed? feed;
        lock (_gate) feed = _feeds.GetValueOrDefault(accountId);
        if (feed is null) return;
        lock (feed.Marks) feed.Flagged.UnionWith(keys);
    }

    /// <summary>
    /// Rows with these keys changed (committed) in whichever accounts have them: each account that
    /// sent one of them reads its own again. An account with none of them is not woken at all, so a
    /// change costs the accounts it shows in and no others.
    /// </summary>
    protected void ChangedAnywhere(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0) return;
        List<(Feed, List<string>?)> marks = [];
        lock (_gate)
        {
            foreach (var feed in _feeds.Values)
            {
                // Still reading its first rows: whatever changed may be in them or not, so all are read again after.
                if (feed.Keys is null) marks.Add((feed, null));
                else if (keys.Where(feed.Keys.Contains).ToList() is { Count: > 0 } own) marks.Add((feed, own));
            }
        }
        foreach (var (feed, own) in marks) Mark(feed, own);
    }

    /// <summary>
    /// Rows with these keys were written (committed), and which accounts' they are is only known by
    /// reading them: a new row, which no feed has sent yet. Every subscribed account reads them, and
    /// the ones that are not its own come back as nothing.
    /// </summary>
    protected void ChangedEverywhere(IReadOnlyCollection<string> keys)
    {
        if (keys.Count == 0) return;
        List<Feed> feeds;
        lock (_gate) feeds = [.. _feeds.Values];
        foreach (var feed in feeds) Mark(feed, keys);
    }

    /// <summary>Adds to what the feed's next delta reads again (everything when <paramref name="keys"/> is null), starting its window if none runs.</summary>
    private void Mark(Feed feed, IReadOnlyCollection<string>? keys)
    {
        lock (feed.Marks)
        {
            if (keys is null) feed.All = true;
            else feed.Dirty.UnionWith(keys);
            if (feed.Scheduled) return;
            feed.Scheduled = true;
        }
        Schedule(feed);
    }

    /// <summary>
    /// Rows were written in bulk for accounts nobody listed (the import of an original VRCX
    /// database): every subscribed account's rows are read again.
    /// </summary>
    public void AllChanged()
    {
        List<string> accounts;
        lock (_gate) accounts = [.. _feeds.Keys];
        foreach (var accountId in accounts) Changed(accountId, null);
    }

    /// <summary>
    /// Something the rows show changed (committed) that is not a row's own key, such as the name of
    /// a user rows refer to: in every account, the rows already sent that match are read again.
    /// </summary>
    protected void ChangedWhere(Func<TRow, bool> matches, string? accountId = null)
    {
        List<Feed> feeds;
        lock (_gate) feeds = accountId is null ? [.. _feeds.Values] : _feeds.TryGetValue(accountId, out var own) ? [own] : [];
        foreach (var feed in feeds)
        {
            lock (feed.Marks)
            {
                feed.Matchers.Add(matches);
                if (feed.Scheduled) continue;
                feed.Scheduled = true;
            }
            Schedule(feed);
        }
    }

    private void Schedule(Feed feed) =>
        _ = Task.Run(async () =>
        {
            await DelayAsync(CoalesceWindow);
            await FlushAsync(feed);
        });

    private async Task FlushAsync(Feed feed)
    {
        await feed.Gate.WaitAsync();
        try
        {
            HashSet<string> dirty;
            List<Func<TRow, bool>> matchers;
            bool all;
            lock (feed.Marks)
            {
                (dirty, matchers, all) = (feed.Dirty, feed.Matchers, feed.All);
                feed.Dirty = [with(StringComparer.Ordinal)];
                feed.Matchers = [];
                feed.All = false;
                feed.Scheduled = false;
            }
            // Not read yet: the subscriber reading it sees these changes already.
            if (feed.Rows is null)
            {
                lock (feed.Marks) feed.Flagged.Clear();
                return;
            }
            if (!all && matchers.Count > 0)
                foreach (var (key, row) in feed.Rows)
                    if (matchers.Any(m => m(row))) dirty.Add(key);
            // A change elsewhere that none of this account's rows show; the extra state may show it.
            var extraAsked = HasExtra && (all || matchers.Count > 0 || ExtraMayChange(dirty));
            if (!all && dirty.Count == 0 && !extraAsked) return;

            var fresh = (all || dirty.Count > 0
                ? await ReadAsync(feed.AccountId, all ? null : dirty, CancellationToken.None)
                : []).ToDictionary(KeyOf, StringComparer.Ordinal);
            List<TRow> upserts = [];
            foreach (var (key, row) in fresh)
            {
                if (feed.Rows.TryGetValue(key, out var before) && before.Equals(row)) continue;
                feed.Rows[key] = row;
                upserts.Add(row.Clone());
            }
            List<string> removed = [];
            foreach (var key in all ? feed.Rows.Keys.ToList() : dirty.ToList())
                if (!fresh.ContainsKey(key) && feed.Rows.Remove(key)) removed.Add(key);
            ExtraChange? extra = null;
            if (extraAsked)
            {
                var freshExtra = await ReadExtraAsync(feed.AccountId, CancellationToken.None);
                if (!Equals(feed.Extra, freshExtra))
                {
                    feed.Extra = freshExtra;
                    extra = new ExtraChange(Copy(freshExtra));
                }
            }
            HashSet<string> flagged;
            lock (feed.Marks)
            {
                flagged = upserts.Select(KeyOf).Where(feed.Flagged.Contains).ToHashSet(StringComparer.Ordinal);
                // What was flagged for the rows read is spent, sent or not.
                if (all) feed.Flagged.Clear();
                else feed.Flagged.ExceptWith(dirty);
            }
            if (upserts.Count == 0 && removed.Count == 0 && extra is null) return;
            var forgotten = Forget(feed.Rows).ToList();
            foreach (var key in forgotten) feed.Rows.Remove(key);

            List<ITopicSink> sinks;
            lock (_gate)
            {
                foreach (var row in upserts) feed.Keys?.Add(KeyOf(row));
                foreach (var key in removed) feed.Keys?.Remove(key);
                foreach (var key in forgotten) feed.Keys?.Remove(key);
                sinks = [.. feed.Sinks];
            }
            var delta = ToDelta(upserts, removed, flagged, extra);
            foreach (var sink in sinks) sink.Delta(delta.Clone());
        }
        catch (Exception ex)
        {
            // The rows sent so far may no longer be what the clients hold after this: start everyone over.
            logger.LogError(ex, "Reading {Topic} changes for {Account} failed", Name, feed.AccountId);
            List<ITopicSink> sinks;
            lock (_gate)
            {
                sinks = [.. feed.Sinks];
                feed.Sinks.Clear();
                feed.Broken = true;
                if (_feeds.GetValueOrDefault(feed.AccountId) == feed) _feeds.Remove(feed.AccountId);
            }
            foreach (var sink in sinks) sink.Close(TopicCloseReason.Error, $"reading {Name} failed");
        }
        finally { feed.Gate.Release(); }
    }

    private void Unsubscribe(Feed feed, ITopicSink sink)
    {
        lock (_gate)
        {
            feed.Sinks.Remove(sink);
            RemoveIfUnused(feed);
        }
    }

    /// <summary>Under the lock. The last subscriber gone: nobody needs the rows kept current; the next one reads them again.</summary>
    private void RemoveIfUnused(Feed feed)
    {
        if (feed.Sinks.Count == 0 && feed.Joining == 0 && _feeds.GetValueOrDefault(feed.AccountId) == feed) _feeds.Remove(feed.AccountId);
    }

    /// <summary>One account's rows as last sent, and its subscribers.</summary>
    private sealed class Feed(string accountId)
    {
        public string AccountId { get; } = accountId;
        /// <summary>Serializes reading the first rows, snapshots and deltas.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>Under Gate. Null until first read.</summary>
        public Dictionary<string, TRow>? Rows { get; set; }
        /// <summary>Under Gate: the extra state as last sent (null for none, and until first read).</summary>
        public IMessage? Extra { get; set; }
        /// <summary>Under Marks: rows flagged and not yet sent.</summary>
        public HashSet<string> Flagged { get; } = [with(StringComparer.Ordinal)];
        /// <summary>Under the topic's lock: the keys of Rows, for matching a change to the accounts that show it. Null until first read.</summary>
        public HashSet<string>? Keys { get; set; }
        /// <summary>Under the topic's lock.</summary>
        public List<ITopicSink> Sinks { get; } = [];
        /// <summary>Under the topic's lock: subscriptions waiting for their snapshot.</summary>
        public int Joining { get; set; }
        /// <summary>Under Gate: reading changes failed and its subscribers were closed.</summary>
        public bool Broken { get; set; }
        /// <summary>The lock for Dirty, Matchers, All and Scheduled.</summary>
        public Lock Marks { get; } = new();
        public HashSet<string> Dirty { get; set; } = [with(StringComparer.Ordinal)];
        /// <summary>Rows that match any of these are read again too.</summary>
        public List<Func<TRow, bool>> Matchers { get; set; } = [];
        public bool All { get; set; }
        public bool Scheduled { get; set; }
    }

    private sealed class Handle(AccountRowsTopic<TRow> topic, Feed feed, ITopicSink sink) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) topic.Unsubscribe(feed, sink);
        }
    }
}
