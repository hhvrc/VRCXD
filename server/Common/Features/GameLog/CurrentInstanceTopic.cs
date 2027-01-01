using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.GameLog;

/// <summary>
/// The "current_instance" topic: the instance the account's game is in and everyone in it, as GET
/// player-list returns it (the state comes from the same <see cref="GameLogQueries.PlayerListAsync"/>),
/// streamed as the instance and whole player rows. The original VRCX keeps this as
/// currentInstanceWorld and currentInstanceUsersData in its instance store.
/// <para>
/// Every account with subscribers has one <see cref="Feed"/>: the instance and rows last sent,
/// shared by all of that account's subscriptions. <see cref="CurrentInstanceWriter"/> says what
/// changed; a feed that shows any of it waits <see cref="CoalesceWindow"/>, reads the player list
/// again and sends what differs from what it sent before. The state is one instance, so it is read
/// whole each time rather than row by row: a game-log batch that fills an instance is one read and
/// one delta, and a change nobody can see is none.
/// </para>
/// <para>
/// A subscription has one snapshot, so the account entering another instance or leaving the game
/// is a delta like any other: the new instance (or none), the players who are not in it removed
/// and those who are upserted.
/// </para>
/// </summary>
public sealed class CurrentInstanceTopic(IDbContextFactory<VrcxContext> dbFactory, IPresenceCache presence, DesktopClients desktops, ILogger<CurrentInstanceTopic> logger) : ILiveTopic
{
    public const string TopicName = "current_instance";

    public static readonly TimeSpan DefaultCoalesceWindow = TimeSpan.FromMilliseconds(250);

    /// <summary>How long changes for an account are gathered before they are sent as one delta.</summary>
    /// <remarks>Settable so tests can widen it to prove coalescing.</remarks>
    public TimeSpan CoalesceWindow { get; set; } = DefaultCoalesceWindow;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Feed> _feeds = new(StringComparer.Ordinal);

    public string Name => TopicName;
    public bool AccountScoped => true;

    /// <summary>Accounts with a feed (someone subscribed), for tests.</summary>
    public int FeedCount
    {
        get { lock (_gate) return _feeds.Count; }
    }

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
                if (feed.Broken) throw new InvalidOperationException("The current instance feed failed while subscribing");
                if (feed.State is null)
                {
                    var state = await ReadAsync(accountId, ct);
                    feed.State = state;
                    lock (_gate) feed.Shown = Shown.Of(state);
                }
                // Under the gate, and the sink joins only now: no delta can reach it before its
                // snapshot, and every delta after it is the change from this state.
                sink.Snapshot(new TopicSnapshot { CurrentInstance = feed.State.Clone() });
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
    /// Something a player list shows changed (committed): every feed that shows any of it reads its
    /// list again. Nothing happens for accounts nobody is subscribed to.
    /// </summary>
    internal void Changed(CurrentInstanceChanges changes)
    {
        if (changes.IsEmpty) return;
        List<Feed> marked = [];
        lock (_gate)
        {
            foreach (var feed in _feeds.Values)
            {
                // Still reading its first state: whatever changed may be in it or not, so it is read again after.
                if (feed.Shown is null || changes.Touches(feed.AccountId, feed.Shown)) marked.Add(feed);
            }
        }
        foreach (var feed in marked) Mark(feed);
    }

    /// <summary>Starts the feed's window if none runs; its end reads the list again.</summary>
    private void Mark(Feed feed)
    {
        lock (feed.Marks)
        {
            if (feed.Scheduled) return;
            feed.Scheduled = true;
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(CoalesceWindow);
            await FlushAsync(feed);
        });
    }

    private async Task FlushAsync(Feed feed)
    {
        await feed.Gate.WaitAsync();
        try
        {
            // Before the read: a change committed from here on starts another window.
            lock (feed.Marks) feed.Scheduled = false;
            // Not read yet: the subscriber reading it sees these changes already.
            if (feed.State is null) return;

            var fresh = await ReadAsync(feed.AccountId, CancellationToken.None);
            var delta = Difference(feed.State, fresh);
            if (delta is null) return;
            feed.State = fresh;
            List<ITopicSink> sinks;
            lock (_gate)
            {
                feed.Shown = Shown.Of(fresh);
                sinks = [.. feed.Sinks];
            }
            foreach (var sink in sinks) sink.Delta(new TopicDelta { CurrentInstance = delta.Clone() });
        }
        catch (Exception ex)
        {
            // The state sent so far may no longer be what the clients hold after this: start everyone over.
            logger.LogError(ex, "Reading the current instance of {Account} failed", feed.AccountId);
            List<ITopicSink> sinks;
            lock (_gate)
            {
                sinks = [.. feed.Sinks];
                feed.Sinks.Clear();
                feed.Broken = true;
                if (_feeds.GetValueOrDefault(feed.AccountId) == feed) _feeds.Remove(feed.AccountId);
            }
            foreach (var sink in sinks) sink.Close(TopicCloseReason.Error, "reading the current instance failed");
        }
        finally { feed.Gate.Release(); }
    }

    /// <summary>What turns <paramref name="before"/> into <paramref name="after"/>; null when they are the same.</summary>
    internal static CurrentInstanceDelta? Difference(CurrentInstanceSnapshot before, CurrentInstanceSnapshot after)
    {
        var delta = new CurrentInstanceDelta();
        if (!before.Instance.Equals(after.Instance)) delta.Instance = after.Instance.Clone();
        var had = before.Players.ToDictionary(p => p.UserId, StringComparer.Ordinal);
        foreach (var player in after.Players)
        {
            if (had.Remove(player.UserId, out var row) && row.Equals(player)) continue;
            delta.Upserts.Add(player.Clone());
        }
        delta.RemovedUserIds.AddRange(had.Keys);
        return delta.Instance is null && delta.Upserts.Count == 0 && delta.RemovedUserIds.Count == 0 ? null : delta;
    }

    private async Task<CurrentInstanceSnapshot> ReadAsync(string accountId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return Snapshot(await new GameLogQueries(db, presence, desktops).PlayerListAsync(accountId, ct));
    }

    private void Unsubscribe(Feed feed, ITopicSink sink)
    {
        lock (_gate)
        {
            feed.Sinks.Remove(sink);
            RemoveIfUnused(feed);
        }
    }

    /// <summary>Under the lock. The last subscriber gone: nobody needs the state kept current; the next one reads it again.</summary>
    private void RemoveIfUnused(Feed feed)
    {
        if (feed.Sinks.Count == 0 && feed.Joining == 0 && _feeds.GetValueOrDefault(feed.AccountId) == feed) _feeds.Remove(feed.AccountId);
    }

    /// <summary>The wire shape of GET player-list: the instance, and the players in the order it lists them.</summary>
    public static CurrentInstanceSnapshot Snapshot(PlayerListResponse list)
    {
        var instance = new CurrentInstance { Location = list.Location ?? "", PcGame = list.PcGame };
        if (list.JoinedAt is { } joined) instance.JoinedAt = Timestamp.FromDateTimeOffset(joined);
        if (list.World is { } w)
        {
            var world = new CurrentInstanceWorld
            {
                Id = w.Id,
                Name = w.Name,
                Description = w.Description ?? "",
                AuthorId = w.AuthorId ?? "",
                AuthorName = w.AuthorName ?? "",
                ImageUrl = w.ImageUrl ?? "",
                ThumbnailImageUrl = w.ThumbnailImageUrl ?? "",
                ReleaseStatus = w.ReleaseStatus ?? "",
                IsHome = w.IsHome,
            };
            world.Tags.AddRange(w.Tags);
            world.Platforms.AddRange(w.Platforms);
            if (w.Capacity is { } capacity) world.Capacity = Unsigned.Of(capacity);
            if (w.RecommendedCapacity is { } recommended) world.RecommendedCapacity = Unsigned.Of(recommended);
            if (w.CreatedAt is { } created) world.CreatedAt = Timestamp.FromDateTimeOffset(created);
            if (w.UpdatedAt is { } updated) world.UpdatedAt = Timestamp.FromDateTimeOffset(updated);
            instance.World = world;
        }
        var snapshot = new CurrentInstanceSnapshot { Instance = instance };
        snapshot.Players.AddRange(list.Players.Select(Player));
        return snapshot;
    }

    /// <summary>The wire shape of one GET player-list row.</summary>
    public static CurrentInstancePlayer Player(PlayerListPlayer p)
    {
        var player = new CurrentInstancePlayer
        {
            UserId = p.UserId,
            DisplayName = p.DisplayName,
            JoinedAt = Timestamp.FromDateTimeOffset(p.JoinedAt),
            TrustLevel = p.TrustLevel,
            DeveloperType = p.DeveloperType,
            Status = p.Status,
            StatusDescription = p.StatusDescription ?? "",
            ThumbnailImageUrl = p.ThumbnailImageUrl ?? "",
            Note = p.Note ?? "",
            Memo = p.Memo ?? "",
            Platform = p.Platform ?? "",
            IsFriend = p.IsFriend,
            IsBlocked = p.IsBlocked,
            IsMuted = p.IsMuted,
            IsAvatarInteractionDisabled = p.IsAvatarInteractionDisabled,
            AgeVerified = p.AgeVerified,
        };
        player.Tags.AddRange(p.Tags);
        player.BioLinks.AddRange(p.BioLinks);
        player.SharedGroups.AddRange(p.SharedGroups.Select(g => new CurrentInstanceSharedGroup { Id = g.Id, Name = g.Name }));
        return player;
    }

    /// <summary>What a feed's state shows, for matching changes against: its instance, its world and who is in it.</summary>
    internal sealed record Shown(string Location, string WorldId, HashSet<string> Players, HashSet<string> Groups)
    {
        public static Shown Of(CurrentInstanceSnapshot state) => new(
            state.Instance.Location,
            // The world of the location tag, also while the server has no record of it yet.
            state.Instance.Location.Split(':', 2)[0],
            state.Players.Select(p => p.UserId).ToHashSet(StringComparer.Ordinal),
            state.Players.SelectMany(p => p.SharedGroups).Select(g => g.Id).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>One account's state as last sent, and its subscribers.</summary>
    private sealed class Feed(string accountId)
    {
        public string AccountId { get; } = accountId;
        /// <summary>Serializes reading the first state, snapshots and deltas.</summary>
        public SemaphoreSlim Gate { get; } = new(1, 1);
        /// <summary>Under Gate. Null until first read.</summary>
        public CurrentInstanceSnapshot? State { get; set; }
        /// <summary>Under the topic's lock: what State shows, for matching changes. Null until first read.</summary>
        public Shown? Shown { get; set; }
        /// <summary>Under the topic's lock.</summary>
        public List<ITopicSink> Sinks { get; } = [];
        /// <summary>Under the topic's lock: subscriptions waiting for their snapshot.</summary>
        public int Joining { get; set; }
        /// <summary>Under Gate: reading changes failed and its subscribers were closed.</summary>
        public bool Broken { get; set; }
        /// <summary>The lock for Scheduled.</summary>
        public Lock Marks { get; } = new();
        /// <summary>A window runs: its end reads the list again.</summary>
        public bool Scheduled { get; set; }
    }

    private sealed class Handle(CurrentInstanceTopic topic, Feed feed, ITopicSink sink) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) topic.Unsubscribe(feed, sink);
        }
    }
}

/// <summary>
/// What one unit of work changed that a player list shows, by what it is about, so only the feeds
/// that show it read again.
/// </summary>
internal sealed class CurrentInstanceChanges
{
    /// <summary>Accounts whose own stay opened or closed, whose home changed, or all of whose rows may have.</summary>
    public HashSet<string> Accounts { get; } = [with(StringComparer.Ordinal)];
    /// <summary>Instances someone entered or left, or whose record was written.</summary>
    public HashSet<string> Locations { get; } = [with(StringComparer.Ordinal)];
    /// <summary>
    /// Instances a user's presence, as VRChat reports it, came into or left. No player list shows
    /// that (its players are the game log's), so no feed reads again for it; the status rules ask
    /// which friends VRChat places in the account's instance, and look again.
    /// </summary>
    public HashSet<string> PresenceLocations { get; } = [with(StringComparer.Ordinal)];
    /// <summary>Worlds whose record was written.</summary>
    public HashSet<string> Worlds { get; } = [with(StringComparer.Ordinal)];
    /// <summary>Users whose listed profile fields, presence or memo changed.</summary>
    public HashSet<string> Users { get; } = [with(StringComparer.Ordinal)];
    /// <summary>What an account keeps on a user changed: its note, a moderation, the friendship.</summary>
    public HashSet<(string AccountId, string UserId)> Kept { get; } = [];
    /// <summary>Something no change tracker saw (an import): every feed reads again.</summary>
    public bool Everything { get; set; }

    public HashSet<string> Memberships { get; } = [with(StringComparer.Ordinal)];
    public HashSet<string> Groups { get; } = [with(StringComparer.Ordinal)];

    public bool IsEmpty => !Everything && Memberships.Count == 0 && Groups.Count == 0 && Accounts.Count == 0 && Locations.Count == 0 && Worlds.Count == 0 && Users.Count == 0 && Kept.Count == 0;

    public bool Touches(string accountId, CurrentInstanceTopic.Shown shown)
    {
        if (Everything || Accounts.Contains(accountId)) return true;
        if (Memberships.Contains(accountId) || Memberships.Overlaps(shown.Players) || Groups.Overlaps(shown.Groups)) return true;
        // The account's own presence is where it is when no game log says so.
        if (Users.Contains(accountId)) return true;
        if (shown.Location.Length > 0 && (Locations.Contains(shown.Location) || Worlds.Contains(shown.WorldId))) return true;
        if (shown.Players.Count == 0) return false;
        return Users.Overlaps(shown.Players) || Kept.Any(k => k.AccountId == accountId && shown.Players.Contains(k.UserId));
    }
}
