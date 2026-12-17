using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat.Models;
using User = VRCX.Common.VrcxDb.User;

namespace VRCX.Common.Features.Friends;

/// <summary>
/// The one writer of an account's friends: every friendship opened or ended goes through here (the
/// pipeline's friend-add and friend-delete, the friend sync's diff, the Unfriend endpoint), and it is
/// what tells <see cref="FriendsTopic"/> a friend changed, so no path can change a friend without a
/// delta. Writes inside the caller's unit of work are announced once it commits
/// (<see cref="CommitHook"/>), with the other changes that unit of work made to what a friend row
/// shows: the user's profile fields, their presence and the memo on them, whichever path made them.
/// The state kept outside Postgres (a pending offline in Redis) is announced by the code that keeps
/// it, through <see cref="PresencePendingChanged"/> and <see cref="DeleteMemoAsync"/>.
/// </summary>
public sealed class FriendWriter(VrchatStore store, FriendsTopic topic, FriendLogTopic log)
{
    /// <summary>friend-add from the pipeline: opens a friendship if none is open. Returns it, or null when one was already open.</summary>
    public Task<Friendship?> AddAsync(VrcxContext db, string accountId, string friendId, DateTimeOffset now, CancellationToken ct) =>
        store.AddFriendAsync(db, accountId, friendId, now, ct);

    /// <summary>friend-delete from the pipeline: ends the open friendship. Returns it, or null when none was open.</summary>
    public Task<Friendship?> RemoveAsync(VrcxContext db, string accountId, string friendId, DateTimeOffset now, CancellationToken ct) =>
        store.RemoveFriendAsync(db, accountId, friendId, now, ct);

    /// <summary>The friend sync's diff of VRChat's whole friend list (<see cref="VrchatStore.SyncFriendsAsync"/>).</summary>
    public Task<VrchatStore.FriendSyncResult> SyncAsync(
        VrcxContext db, string accountId, CurrentUser me, IReadOnlyList<LimitedUserFriend> friends, IReadOnlySet<string> stillFriends, DateTimeOffset now, CancellationToken ct,
        DateTimeOffset? fetchStarted = null, Func<string, PresenceKind, string?, Task<bool>>? holdOffline = null, bool firstSync = false) =>
        store.SyncFriendsAsync(db, accountId, me, friends, stillFriends, now, ct, fetchStarted, holdOffline, firstSync);

    /// <summary>
    /// Sets last_confirmed_at on the friendships a sync confirmed, in one statement after its save
    /// rather than one UPDATE per friend. No row shows it, so there is nothing to announce.
    /// </summary>
    public static Task ConfirmAsync(VrcxContext db, VrchatStore.FriendSyncResult result, DateTimeOffset now, CancellationToken ct) =>
        result.Confirmed.Count == 0
            ? Task.CompletedTask
            : db.Friendships.Where(f => result.Confirmed.Contains(f.Id)).ExecuteUpdateAsync(s => s.SetProperty(f => f.LastConfirmedAt, now), ct);

    /// <summary>
    /// The account unfriended them through VRCXD (VRChat said yes): the friendship ends now, as the
    /// pipeline's friend-delete would end it. Saves.
    /// </summary>
    public async Task UnfriendAsync(VrcxContext db, string accountId, string friendId, DateTimeOffset now, CancellationToken ct)
    {
        var open = await db.Friendships.CurrentOf(accountId).Where(f => f.FriendUserId == friendId).ToListAsync(ct);
        foreach (var friendship in open) friendship.EndedAt = now;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// The account sent or withdrew a friend request through VRCXD: a FriendRequest or
    /// CancelFriendRequest row of its friend log, with the name they had then. Saves.
    /// </summary>
    public static async Task LogRequestAsync(VrcxContext db, string accountId, string userId, string type, DateTimeOffset now, CancellationToken ct)
    {
        var name = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct);
        db.FriendRequestEvents.Add(new FriendRequestEvent { OwnerUserId = accountId, TargetUserId = userId, DisplayName = name ?? userId, Type = type, CreatedAt = now });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Removes a row from the account's friend log view; the history behind it stays. Saves.</summary>
    public static async Task HideLogEntryAsync(VrcxContext db, string accountId, string key, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.FriendLogHiddenEntries.AnyAsync(h => h.OwnerUserId == accountId && h.EntryKey == key, ct)) return;
        db.FriendLogHiddenEntries.Add(new FriendLogHiddenEntry { OwnerUserId = accountId, EntryKey = key, HiddenAt = now });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes the user's memo and announces the changed friend rows after commit.</summary>
    public async Task DeleteMemoAsync(VrcxContext db, string userId, CancellationToken ct)
    {
        var memo = await db.UserMemos.SingleOrDefaultAsync(m => m.UserId == userId, ct);
        if (memo is null) return;
        db.UserMemos.Remove(memo);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>A pending offline for the user was queued or dropped in Redis (<see cref="PresenceDebouncer"/>).</summary>
    public void PresencePendingChanged(string userId) => topic.UsersChanged([userId]);

    /// <summary>
    /// The presence of these users was put right in Redis from the log, outside any unit of work
    /// (RedisPresenceCache.ReconcileAsync, when Redis comes back): their rows show it.
    /// </summary>
    public void PresenceReconciled(IReadOnlyCollection<string> userIds) => topic.UsersChanged(userIds);

    /// <summary>
    /// Friendships, users and memos were written without a change tracker (the import of an original
    /// VRCX database): every subscribed account's friend list is read again.
    /// </summary>
    public void HistoryImported()
    {
        topic.AllChanged();
        log.AllChanged();
    }

    /// <summary>The user columns a friend row shows (FriendQueries.ListFriendsAsync): a change to only others is not announced.</summary>
    private static readonly HashSet<string> ListedColumns =
    [
        nameof(User.DisplayName), nameof(User.TrustLevel), nameof(User.Status), nameof(User.StatusDescription),
        nameof(User.LastActivity), nameof(User.LastLogin), nameof(User.IconUrl), nameof(User.CurrentAvatarThumbnailImageUrl),
        nameof(User.CurrentAvatarImageUrl), nameof(User.Tags), nameof(User.DeveloperType), nameof(User.LastPlatform),
        nameof(User.IconFrame), nameof(User.ProfileEffect),
    ];

    /// <summary>What one unit of work changes about friends, read before its save, as the announcement of it; null when nothing.</summary>
    private Action? Collect(VrcxContext db)
    {
        HashSet<string> users = [with(StringComparer.Ordinal)];
        HashSet<string> history = [with(StringComparer.Ordinal)];
        HashSet<string> baseline = [with(StringComparer.Ordinal)];
        var requests = new List<FriendRequestEvent>();
        var hidden = new List<FriendLogHiddenEntry>();
        var friendships = new List<(string AccountId, string UserId)>();
        // The account's friend list read for the first time: LastFriendSyncAt is set in the same unit
        // of work as the friendships it found (the sync's `initial`).
        HashSet<string> firstSyncs = [with(StringComparer.Ordinal)];
        var added = new List<(string AccountId, string UserId)>();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            switch (entry.Entity)
            {
                case Friendship f when entry.State is EntityState.Added or EntityState.Deleted
                    || (entry.State == EntityState.Modified && entry.Property(nameof(Friendship.EndedAt)).IsModified):
                    // Adding or removing a starting date can change which other friends
                    // the shared first-sync baseline suppresses.
                    if (entry.State is EntityState.Added or EntityState.Deleted) baseline.Add(f.OwnerUserId);
                    friendships.Add((f.OwnerUserId, f.FriendUserId));
                    if (entry.State == EntityState.Added) added.Add((f.OwnerUserId, f.FriendUserId));
                    break;
                case Account a when entry.State == EntityState.Modified && entry.Property(nameof(Account.LastFriendSyncAt)) is { IsModified: true, OriginalValue: null }:
                    firstSyncs.Add(a.UserId);
                    break;
                case User u when entry.State == EntityState.Modified && entry.Properties.Any(p => p.IsModified && ListedColumns.Contains(p.Metadata.Name)):
                    if (entry.Property(nameof(User.DisplayName)).IsModified) history.Add(u.Id);
                    users.Add(u.Id);
                    break;
                case FriendRequestEvent request when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                    requests.Add(request);
                    break;
                case FriendLogHiddenEntry hide when entry.State == EntityState.Added:
                    hidden.Add(hide);
                    break;
                case FriendLogHiddenEntry restored when entry.State == EntityState.Deleted:
                    baseline.Add(restored.OwnerUserId);
                    break;
                case UserDisplayNameChange name when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                    history.Add(name.UserId);
                    break;
                case UserTrustChange trust when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                    history.Add(trust.UserId);
                    break;
                case UserMemo m when entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted:
                    users.Add(m.UserId);
                    break;
            }
        }
        users.UnionWith(db.Presence.ChangedUserIds);
        if (users.Count == 0 && friendships.Count == 0 && history.Count == 0 && requests.Count == 0 && hidden.Count == 0 && baseline.Count == 0) return null;
        // Before the changes that send them.
        var initial = added.Where(f => firstSyncs.Contains(f.AccountId)).ToList();
        return () =>
        {
            foreach (var group in initial.GroupBy(f => f.AccountId))
                topic.FriendshipsFoundInitially(group.Key, group.Select(f => f.UserId).Distinct().ToList());
            topic.UsersChanged(users);
            foreach (var group in friendships.GroupBy(f => f.AccountId))
            {
                var ids = group.Select(f => f.UserId).Distinct().ToList();
                topic.FriendshipsChanged(group.Key, ids);
                if (!baseline.Contains(group.Key)) log.Changed(group.Key, ids);
            }
            foreach (var account in baseline) log.Changed(account, null);
            foreach (var group in requests.GroupBy(r => r.OwnerUserId))
                log.Changed(group.Key, group.Select(r => r.TargetUserId).Distinct().ToList());
            foreach (var group in hidden.GroupBy(h => h.OwnerUserId))
                log.Hidden(group.Key, group.Select(h => h.EntryKey).ToHashSet(StringComparer.Ordinal));
            log.HistoryChanged(history);
        };
    }

    /// <summary>
    /// The writer's commit step: reads what a SaveChanges is about to write and announces it once it
    /// committed (registered after PresenceFlushInterceptor, so Redis has the presence by then). Inside
    /// an explicit transaction that is when the transaction commits, not the save (<see cref="AfterCommit"/>).
    /// Resolved lazily: the writer needs the context factory this hook is part of.
    /// </summary>
    public sealed class CommitHook(Lazy<FriendWriter> writer, AfterCommit afterCommit) : CommitAnnouncer(afterCommit)
    {
        protected override Action? Collect(VrcxContext db) => writer.Value.Collect(db);
    }
}
