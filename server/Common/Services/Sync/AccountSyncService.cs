using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Live;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;
// Entity names that also exist as API models resolve to the entities here; the API side is Vrchat.Models.*.
using User = VRCX.Common.VrcxDb.User;
using World = VRCX.Common.VrcxDb.World;
using Avatar = VRCX.Common.VrcxDb.Avatar;
using Group = VRCX.Common.VrcxDb.Group;
using Instance = VRCX.Common.VrcxDb.Instance;

namespace VRCX.Common.Services.Sync;

/// <summary>
/// The pull side: fetches what VRChat knows about an account and stores it. The friend sync is
/// cheap and frequent; the full sync pulls the rest (groups, favorites, moderations, notes,
/// notifications) on a longer cycle. The Refresh* methods fetch-and-store one object on demand.
/// </summary>
public interface IAccountSyncService
{
    Task SyncFriendsAsync(string accountId, CancellationToken ct);
    /// <summary>
    /// The original's 5-minute getCurrentUser. The friend list is only fetched too when the last one is
    /// over an hour old, as the original refreshes it hourly (the full sync does that).
    /// </summary>
    Task RefreshCurrentUserAsync(string accountId, CancellationToken ct);
    /// <summary>
    /// The original's getUser for a friend whose presence contradicts itself (online in an offline
    /// location, offline in an instance), at most once in 10 seconds per friend as there.
    /// </summary>
    Task RefetchFriendAsync(string accountId, string userId, CancellationToken ct);
    /// <summary>Reads the account's notifications again (the original's refreshNotifications).</summary>
    Task SyncNotificationsAsync(string accountId, CancellationToken ct);
    Task SyncEverythingAsync(string accountId, CancellationToken ct, bool periodic = false);
    Task<User?> RefreshUserAsync(string accountId, string userId, CancellationToken ct);
    /// <summary>Reads profile/{id}, the source of the bio, and stores it.</summary>
    Task RefreshProfileAsync(string accountId, string userId, CancellationToken ct);
    Task<World?> RefreshWorldAsync(string accountId, string worldId, CancellationToken ct);
    Task<Avatar?> RefreshAvatarAsync(string accountId, string avatarId, CancellationToken ct);
    Task<Group?> RefreshGroupAsync(string accountId, string groupId, CancellationToken ct);
    Task<Instance?> RefreshInstanceAsync(string accountId, string location, CancellationToken ct);
    Task SyncFavoritesAsync(string accountId, CancellationToken ct);
    Task AddFavoriteAsync(string accountId, string type, string targetId, string group, CancellationToken ct);
    Task RemoveFavoriteAsync(string accountId, string targetId, CancellationToken ct);
    Task AddLocalFavoriteAsync(string accountId, FavoriteType type, string targetId, string group, CancellationToken ct);
}

/// <inheritdoc />
public sealed class AccountSyncService(
    IAccountSessionManager sessions,
    IDbContextFactory<VrcxContext> dbFactory,
    VrchatStore store,
    ILiveEventBus bus,
    FriendWriter friendWriter,
    VRCX.Common.Features.Notifications.NotificationRefresh notifications,
    ILogger<AccountSyncService> logger,
    PresenceDebouncer debouncer,
    TimeProvider time,
    VRCX.Common.Services.Presence.PresenceLocks presenceLocks,
    VrchatReadCache readCache) : IAccountSyncService
{
    private readonly TimeProvider _time = time;
    // The same friend is another account's friend too, and that account's pipeline or sync may be
    // writing their presence right now: see PresenceLocks.
    private readonly VRCX.Common.Services.Presence.PresenceLocks _presenceLocks = presenceLocks;
    // One profile write per user at a time, as the original's pendingProfileUpdates (upstream
    // ba3d43fb): the dialog's refresh, the background refresh and every account that has the user
    // as a friend can fetch profile/{id} together, and two writes side by side would both read the
    // old bio and both record the change. The same keyed lock as presence's, a set of its own.
    private readonly VRCX.Common.Services.Presence.PresenceLocks _profileLocks = new();

    // One sync per account at a time: a manual sync, the login-triggered one and the Hangfire
    // jobs can overlap, and two of them inserting the same new users race on the primary key.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    private async Task<IDisposable> LockAsync(string accountId, CancellationToken ct)
    {
        var gate = _locks.GetOrAdd(accountId, _ => new SemaphoreSlim(1, 1));
        // A refresh asked for in a request waits here behind a sync already running: the
        // Server-Timing header's "lock" phase.
        var waiting = VRCX.Vrchat.RequestTimings.Now();
        await gate.WaitAsync(ct);
        VRCX.Vrchat.RequestTimings.Current?.AddSyncLock(VRCX.Vrchat.RequestTimings.Since(waiting));
        return new Releaser(gate);
    }

    private sealed class Releaser(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    public async Task SyncFriendsAsync(string accountId, CancellationToken ct)
    {
        using var _ = await LockAsync(accountId, ct);
        await SyncFriendsCoreAsync(accountId, ct);
    }

    /// <summary>How old the stored friend list may get before the 5-minute refresh fetches it again.</summary>
    public static readonly TimeSpan FriendListMaxAge = TimeSpan.FromHours(1);

    public async Task RefreshCurrentUserAsync(string accountId, CancellationToken ct)
    {
        using var _ = await LockAsync(accountId, ct);
        DateTimeOffset? lastFriendSync;
        await using (var check = await dbFactory.CreateDbContextAsync(ct))
            lastFriendSync = await check.Accounts.Where(a => a.UserId == accountId).Select(a => a.LastFriendSyncAt).FirstOrDefaultAsync(ct);
        if (lastFriendSync is null || _time.GetUtcNow() - lastFriendSync > FriendListMaxAge)
        {
            await SyncFriendsCoreAsync(accountId, ct);
            return;
        }

        var client = sessions.Require(accountId);
        var fetchStarted = _time.GetUtcNow();
        var me = await client.GetCurrentUserAsync(ct);
        var now = _time.GetUtcNow();
        List<string> cameOnline;
        var published = new List<ServerEvent>();
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var friendIds = await db.Friendships.AsNoTracking().CurrentOf(accountId).Select(f => f.FriendUserId).ToListAsync(ct);
            using var presenceHeld = await _presenceLocks.AcquireAsync(friendIds.Append(accountId), ct);
            await store.UpsertCurrentUserAsync(db, me, now, ct);
            var account = await db.Accounts.FindAsync([accountId], ct);
            if (account is not null) ApplyCurrentUser(account, me);
            if (account is not null) await store.RecordAvatarWearAsync(db, account, me.CurrentAvatar, now, ct);
            cameOnline = await ReconcileFriendStatesAsync(db, friendIds, me, fetchStarted, now, published, ct);
            await db.SaveChangesAsync(ct);
        }
        foreach (var serverEvent in published) bus.Publish(serverEvent);
        await sessions.PersistCookiesAsync(accountId, ct);

        // Someone who came online unseen is somewhere the id lists do not say. A few are asked about
        // one by one, as the original's "online friend in an offline location" getUser; when many
        // were missed the friend list answers for all of them in fewer requests.
        if (cameOnline.Count > ReconcileRefetchLimit)
        {
            // As in the original's refreshFriends, use the current user we just read. Reapplying
            // it after the pages arrive could also undo a newer profile update from the pipeline.
            await SyncFriendPagesAsync(accountId, client, me, fetchStarted, currentUserStored: true, ct);
            return;
        }
        foreach (var id in cameOnline)
        {
            try
            {
                // VRChat's list and its own answer about the friend can disagree for as long as they
                // like; asking again every five minutes would not settle it. The hourly friend list does.
                if (!await RefetchFriendCoreAsync(accountId, id, ct)) _reconcileUnsettled[id] = now;
            }
            catch (Exception ex) when (ex is VrchatApiException and not VrchatUnauthorizedException or HttpRequestException)
            {
                logger.LogWarning(ex, "Could not ask VRChat where {User} is for {Account}", id, accountId);
            }
        }
    }

    // Friends the id lists call online whose own record did not say so, and when that was found.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _reconcileUnsettled = new();

    /// <summary>How many friends the 5-minute reconcile asks about one by one before it reads the friend list instead.</summary>
    public const int ReconcileRefetchLimit = 10;

    /// <summary>
    /// The original's refreshFriendsStatus: every getCurrentUser carries the ids of the friends who
    /// are online, active and offline, and a friend whose stored state disagrees missed a pipeline
    /// event. Going offline or active is applied here (held for the pending-offline delay when they
    /// were online); the ids of those who came online are returned, because where they are is not
    /// in the lists.
    /// </summary>
    private async Task<List<string>> ReconcileFriendStatesAsync(
        VrcxContext db, List<string> friendIds, CurrentUser me, DateTimeOffset fetchStarted, DateTimeOffset now, List<ServerEvent> published, CancellationToken ct)
    {
        var online = me.OnlineFriends.ToHashSet(StringComparer.Ordinal);
        var active = me.ActiveFriends.ToHashSet(StringComparer.Ordinal);
        // A friend VRChat's own lists do not have at all is the friend sync's to judge, not this.
        var listed = me.Friends.ToHashSet(StringComparer.Ordinal);
        await store.PreloadPresenceAsync(db, friendIds, ct);

        var cameOnline = new List<string>();
        var changed = new List<(string Id, PresenceKind Kind)>();
        foreach (var id in friendIds)
        {
            if (!listed.Contains(id)) continue;
            var current = await store.GetPresenceAsync(db, id, ct);
            // Never seen yet, or the pipeline said something newer than this getCurrentUser.
            if (current.PresenceChangedAt is null || current.PresenceChangedAt > fetchStarted) continue;
            var state = online.Contains(id) ? UserState.Online : active.Contains(id) ? UserState.Active : UserState.Offline;
            if (state == current.State)
            {
                _reconcileUnsettled.TryRemove(id, out _);
                continue;
            }
            if (state == UserState.Online)
            {
                if (_reconcileUnsettled.TryGetValue(id, out var asked) && now - asked < FriendListMaxAge) continue;
                cameOnline.Add(id);
            }
            else changed.Add((id, state == UserState.Active ? PresenceKind.Active : PresenceKind.Offline));
        }
        if (changed.Count == 0) return cameOnline;

        await VrchatStore.PreloadUsersAsync(db, changed.Select(c => c.Id), ct);
        foreach (var (id, kind) in changed)
        {
            if (await db.Users.FindAsync([id], ct) is not { } user) continue;
            var current = await store.GetPresenceAsync(db, id, ct);
            if (current.State == UserState.Online && await debouncer.ScheduleAsync(id, kind, null, now, ct)) continue;
            if (await store.ApplyPresenceAsync(db, user, kind, null, null, null, now, ct) is { } presence) published.Add(LiveEvents.Presence(user, presence));
        }
        return cameOnline;
    }

    // The original's $lastFetch: when each friend was last asked about on their own.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _refetched = new();

    /// <summary>The original fetches a friend again at most once in this long.</summary>
    public static readonly TimeSpan RefetchThrottle = TimeSpan.FromSeconds(10);

    public Task RefetchFriendAsync(string accountId, string userId, CancellationToken ct) => RefetchFriendCoreAsync(accountId, userId, ct);

    /// <summary>False when the answer changed nothing that is stored (or none was asked for).</summary>
    private async Task<bool> RefetchFriendCoreAsync(string accountId, string userId, CancellationToken ct)
    {
        var fetchStarted = _time.GetUtcNow();
        if (_refetched.TryGetValue(userId, out var last) && fetchStarted - last < RefetchThrottle) return false;
        if (_refetched.Count > 1000)
            foreach (var old in _refetched.Where(r => fetchStarted - r.Value >= RefetchThrottle).ToList()) _refetched.TryRemove(old);
        _refetched[userId] = fetchStarted;

        var api = await sessions.Require(accountId).GetUserAsync(userId, ct);
        if (api is null) return false;
        var now = _time.GetUtcNow();
        using var presenceHeld = await _presenceLocks.AcquireAsync([userId, api.Id], ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var user = await store.UpsertUserAsync(db, api, now, ct);
        var before = await store.GetPresenceAsync(db, user.Id, ct);
        var presence = await ApplyFetchedPresenceAsync(db, user, api, fetchStarted, now, ct);
        var changed = presence is not null || await store.GetPresenceAsync(db, user.Id, ct) != before;
        await db.SaveChangesAsync(ct);
        if (presence is not null) bus.Publish(LiveEvents.Presence(user, presence));
        return changed;
    }

    /// <summary>
    /// What a fetched user object says about where they are, written as a presence change with its
    /// presence_events row. Someone whose presence was never tracked (not a friend) only has their
    /// state noted. Leaving online is held for the pending-offline delay, as everywhere.
    /// VRChat tells an account where only its own friends are: the record of someone tracked for
    /// another account on this server, fetched by an account that is not their friend, reads
    /// offline whatever they are doing, and says nothing.
    /// </summary>
    private async Task<PresenceEvent?> ApplyFetchedPresenceAsync(VrcxContext db, User user, VRCX.Vrchat.Models.User api, DateTimeOffset fetchStarted, DateTimeOffset now, CancellationToken ct)
    {
        var current = await store.GetPresenceAsync(db, user.Id, ct);
        var state = VrcxEnums.ParseUserState(api.State);
        if (current.PresenceChangedAt is null)
        {
            store.NoteUntrackedState(db, user.Id, current, state, api.Platform);
            return null;
        }
        if (!api.IsFriend || current.PresenceChangedAt > fetchStarted) return null;

        if (state == UserState.Online)
        {
            await debouncer.CancelAsync(user.Id, ct);
            var location = api.Location is null or "" or "offline" or "offline:offline" ? null : api.Location;
            // Already online: a move, not a second "came online".
            var kind = current.State == UserState.Online ? PresenceKind.Location : PresenceKind.Online;
            return await store.ApplyPresenceAsync(db, user, kind, location, api.TravelingToLocation, api.Platform, now, ct);
        }
        if (state == current.State) return null;
        var leaving = state == UserState.Active ? PresenceKind.Active : PresenceKind.Offline;
        if (current.State == UserState.Online && await debouncer.ScheduleAsync(user.Id, leaving, api.Platform, now, ct)) return null;
        return await store.ApplyPresenceAsync(db, user, leaving, null, null, api.Platform, now, ct);
    }

    private static void ApplyCurrentUser(Account account, CurrentUser me)
    {
        account.HomeLocation = me.HomeLocation;
        account.FriendGroupNames = me.FriendGroupNames.ToArray();
        account.TwoFactorEnabled = me.TwoFactorAuthEnabled;
        account.SharedConnectionsOptOut = me.HasSharedConnectionsOptOut;
    }

    private async Task SyncFriendsCoreAsync(string accountId, CancellationToken ct, Action<DateTimeOffset?>? activityRead = null)
    {
        var client = sessions.Require(accountId);
        // The pipeline keeps reporting while the pages are read; what it says after this is newer.
        var fetchStarted = _time.GetUtcNow();
        var me = await client.GetCurrentUserAsync(ct);
        // The hourly moderation step still needs the profile if a later friend page fails.
        activityRead?.Invoke(me.LastActivity);
        await SyncFriendPagesAsync(accountId, client, me, fetchStarted, currentUserStored: false, ct);
    }

    private async Task SyncFriendPagesAsync(string accountId, VrchatApiClient client, CurrentUser me,
        DateTimeOffset fetchStarted, bool currentUserStored, CancellationToken ct)
    {
        var friends = await client.GetAllFriendsAsync(ct, (ex, row) =>
            logger.LogWarning(ex, "A friend in {Account}'s friend list did not decode and is left as stored: {Row}", accountId, row.Length > 500 ? row[..500] : row));
        var now = _time.GetUtcNow();

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (!currentUserStored) await store.UpsertCurrentUserAsync(db, me, now, ct);
        var stillFriends = await FindMissedFriendsAsync(db, client, accountId, me, friends, ct);
        VrchatStore.FriendSyncResult diff;
        // The first read of an account's friend list finds every friend "added".
        bool firstSync;
        // Taken after the requests to VRChat above, which may be slow, and held until the save.
        using (await _presenceLocks.AcquireAsync(friends.Select(f => f.Id).Append(accountId), ct))
        {
            var account = await db.Accounts.FindAsync([accountId], ct);
            firstSync = account is { LastFriendSyncAt: null };
            diff = await friendWriter.SyncAsync(db, accountId, me, friends, stillFriends, now, ct, fetchStarted,
                (id, kind, platform) => debouncer.ScheduleAsync(id, kind, platform, now, ct), firstSync);
            if (account is not null)
            {
                account.LastFriendSyncAt = now;
                if (!currentUserStored)
                {
                    await store.RecordAvatarWearAsync(db, account, me.CurrentAvatar, now, ct);
                    ApplyCurrentUser(account, me);
                }
            }
            await db.SaveChangesAsync(ct);
        }
        await FriendWriter.ConfirmAsync(db, diff, now, ct);
        await sessions.PersistCookiesAsync(accountId, ct);

        if (diff.Added.Count > 0 || diff.Removed.Count > 0)
        {
            var names = friends.ToDictionary(f => f.Id, f => f.DisplayName);
            var numbers = await db.Friendships.Where(f => f.OwnerUserId == accountId).OrderByDescending(f => f.Id)
                .Select(f => new { f.FriendUserId, f.FriendNumber }).ToListAsync(ct);
            foreach (var added in diff.Added)
                bus.Publish(LiveEvents.Friendship(accountId, added, names.GetValueOrDefault(added, added), true, numbers.FirstOrDefault(n => n.FriendUserId == added)?.FriendNumber ?? 0, initial: firstSync));
            foreach (var removed in diff.Removed)
                bus.Publish(LiveEvents.Friendship(accountId, removed, removed, false, numbers.FirstOrDefault(n => n.FriendUserId == removed)?.FriendNumber ?? 0));
        }
    }

    // The friend list is paged and shifts while it is read, so someone can be missing from it for one
    // sync without having gone anywhere. Like the original, an unfriend only counts once the account's
    // own friend ids and VRChat's friend status both agree. Without an answer they stay friends.
    private async Task<IReadOnlySet<string>> FindMissedFriendsAsync(
        VrcxContext db, VrchatApiClient client, string accountId, CurrentUser me, IReadOnlyList<LimitedUserFriend> friends, CancellationToken ct)
    {
        var listed = friends.Select(f => f.Id).ToHashSet(StringComparer.Ordinal);
        var missing = await db.Friendships.AsNoTracking()
            .CurrentOf(accountId).Where(f => !listed.Contains(f.FriendUserId))
            .Select(f => f.FriendUserId).ToListAsync(ct);
        var ids = me.Friends.ToHashSet(StringComparer.Ordinal);
        HashSet<string> stillFriends = [with(StringComparer.Ordinal)];
        foreach (var id in missing)
        {
            if (ids.Contains(id))
            {
                stillFriends.Add(id);
                continue;
            }
            try
            {
                var status = await client.GetFriendStatusAsync(id, ct);
                if (status is null || status.IsFriend) stillFriends.Add(id);
            }
            catch (VrchatApiException ex)
            {
                logger.LogWarning(ex, "Could not confirm unfriend of {User} for {Account}", id, accountId);
                stillFriends.Add(id);
            }
        }
        return stillFriends;
    }

    // The original's onGroupLeft fetches the group before believing the list, and keeps the group
    // when VRChat still says "member" (upstream #1455: "Left group" for the account's own groups).
    // One GET per open membership the list left out; none when nothing is missing. Without an
    // answer the membership stays, as the original's failed request left it.
    private async Task<IReadOnlySet<string>> FindMissedGroupsAsync(
        VrcxContext db, VrchatApiClient client, string accountId, IReadOnlySet<string> listed, CancellationToken ct)
    {
        var missing = await db.GroupMembers.AsNoTracking()
            .Where(m => m.UserId == accountId && m.LeftAt == null && !listed.Contains(m.GroupId))
            .Select(m => m.GroupId).ToListAsync(ct);
        HashSet<string> stillMember = [with(StringComparer.Ordinal)];
        foreach (var id in missing)
        {
            try
            {
                var group = await client.GetGroupAsync(id, includeRoles: false, ct);
                if ((group?.MembershipStatus ?? group?.MyMember?.MembershipStatus) == GroupMemberStatusValues.Member)
                {
                    logger.LogInformation("Group {Group} is missing from {Account}'s group list but VRChat still says member", id, accountId);
                    stillMember.Add(id);
                }
            }
            catch (VrchatApiException ex) when (ex is not VrchatUnauthorizedException)
            {
                logger.LogWarning(ex, "Could not confirm {Account} left group {Group}", accountId, id);
                stillMember.Add(id);
            }
        }
        return stillMember;
    }

    public async Task SyncEverythingAsync(string accountId, CancellationToken ct, bool periodic = false)
    {
        using var _ = await LockAsync(accountId, ct);
        var client = sessions.Require(accountId);
        DateTimeOffset? lastActivity = null;
        await Step("friends", () => SyncFriendsCoreAsync(accountId, ct, activity => lastActivity = activity));

        await Step("groups", async () =>
        {
            var groups = await client.GetUserGroupsWithRepresentationAsync(accountId, ct);
            Dictionary<string, GroupBefore> before;
            List<string> stale;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                before = await GroupSnapshotAsync(db, accountId, ct);
                stale = await GroupsToFetchAsync(db, groups, before, _time.GetUtcNow(), ct);
                var listed = groups.Select(g => g.GroupId).ToHashSet(StringComparer.Ordinal);
                // Upstream #1455: a group the list leaves out is asked about on its own before it counts
                // as left. That GET is the membership check, apart from the daily full-record refetch.
                var stillMember = await FindMissedGroupsAsync(db, client, accountId, listed, ct);
                await store.SyncUserGroupsAsync(db, accountId, groups, _time.GetUtcNow(), ct, stillMember);
                // The original's onGroupLeft: a group the account was in and VRChat no longer lists.
                foreach (var left in before.Values.Where(b => !listed.Contains(b.GroupId) && !stillMember.Contains(b.GroupId)))
                    db.Notifications.Add(VrchatStore.GroupChangeNotice(accountId, left.GroupId, left.Name, left.IconUrl, "Left group", _time.GetUtcNow()));
                await db.SaveChangesAsync(ct);
            }

            // Roles and the account's own membership details come from the full group object, which
            // is fetched only for the groups that need it (see GroupsToFetchAsync). Whatever was
            // fetched is stored even when a later fetch fails, as one save per group did before.
            var fetched = new List<VRCX.Vrchat.Models.Group>();
            try
            {
                foreach (var groupId in stale)
                    if (await client.GetGroupAsync(groupId, includeRoles: true, ct) is { } full) fetched.Add(full);
            }
            finally
            {
                if (fetched.Count > 0) await StoreFullGroupsAsync(accountId, fetched, before, ct);
            }
        });

        await Step("favorites", () => SyncFavoritesCoreAsync(accountId, ct));

        await Step("player moderations", async () =>
        {
            // The original's updateLoop checks the current user's activity for hourly refreshes.
            // Use the fresh profile from this sync. The stored profile retains omitted fields.
            if (periodic && !(lastActivity > _time.GetUtcNow().AddHours(-1))) return;
            var moderations = await client.GetPlayerModerationsAsync(ct);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await store.SyncPlayerModerationsAsync(db, accountId, moderations, _time.GetUtcNow(), ct);
            await db.SaveChangesAsync(ct);
        });

        await Step("user notes", async () =>
        {
            var notes = new List<Vrchat.Models.UserNote>();
            for (var offset = 0; ; offset += 100)
            {
                var page = await client.GetUserNotesAsync(100, offset, ct);
                notes.AddRange(page);
                if (page.Count < 100) break;
            }
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            await store.SyncUserNotesAsync(db, accountId, notes, _time.GetUtcNow(), ct);
            await db.SaveChangesAsync(ct);
        });

        await Step("notifications", () => periodic ? notifications.FetchRecentAsync(client, accountId, ct) : SyncNotificationsAsync(accountId, ct));

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await db.Accounts.Where(a => a.UserId == accountId)
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.LastFullSyncAt, _time.GetUtcNow()), ct);
        }
        await sessions.PersistCookiesAsync(accountId, ct);

        async Task Step(string name, Func<Task> work)
        {
            try
            {
                await work();
            }
            catch (VrchatUnauthorizedException)
            {
                throw;
            }
            catch (Exception ex) when (ex is VrchatApiException or HttpRequestException or TaskCanceledException or System.Text.Json.JsonException && !ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Full sync step '{Step}' failed for {Account}; the rest continues", name, accountId);
            }
        }
    }

    public Task SyncNotificationsAsync(string accountId, CancellationToken ct) =>
        notifications.FetchAsync(sessions.Require(accountId), accountId, ct);

    public async Task<User?> RefreshUserAsync(string accountId, string userId, CancellationToken ct)
    {
        var fetchStarted = _time.GetUtcNow();
        var client = sessions.Require(accountId);
        // The public profile does not depend on the user, and neither read is paced
        // (VrchatRatePolicy.Upstream): it goes out beside users/{id} and is stored after the user,
        // as before, so a refresh waits for the slower of the two instead of both in turn.
        var profileRead = client.GetPublicProfileAsync(userId, ct);
        VRCX.Vrchat.Models.User? api;
        try
        {
            api = await client.GetUserAsync(userId, ct);
        }
        catch
        {
            await ObserveAsync(profileRead);
            throw;
        }
        if (api is null)
        {
            await ObserveAsync(profileRead);
            return null;
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // The state goes through the presence log like any other change: written straight onto the
        // presence, an online friend would turn offline with no row, and their pending offline
        // would find nothing left to do.
        var user = await store.UpsertUserAsync(db, api, _time.GetUtcNow(), ct);
        var presence = await ApplyFetchedPresenceAsync(db, user, api, fetchStarted, _time.GetUtcNow(), ct);
        if (await store.ApplySeenNoteAsync(db, accountId, userId, api.Note, _time.GetUtcNow(), ct))
        {
            // As the original's getLatestUserNotes: the newest notes hold the one just written.
            var latest = await sessions.Require(accountId).GetUserNotesAsync(10, 0, ct);
            await store.SyncUserNotesAsync(db, accountId, latest, _time.GetUtcNow(), ct, complete: false);
        }
        await db.SaveChangesAsync(ct);
        if (presence is not null) bus.Publish(LiveEvents.Presence(user, presence));
        await StoreProfileAsync(accountId, userId, await profileRead, ct);
        await db.Entry(user).ReloadAsync(ct);
        return user;

        static async Task ObserveAsync(Task read)
        {
            try
            {
                await read;
            }
            catch
            {
                // The user's own read decides the outcome; the profile beside it is not wanted.
            }
        }
    }

    public async Task RefreshProfileAsync(string accountId, string userId, CancellationToken ct) =>
        await StoreProfileAsync(accountId, userId, await sessions.Require(accountId).GetPublicProfileAsync(userId, ct), ct);

    private async Task StoreProfileAsync(string accountId, string userId, PublicProfile? profile, CancellationToken ct)
    {
        // The user dialog's profile tab reads this same profile/{id}: the original fetches it once per
        // dialog open (updateUserDialogProfile), so the dialog's refresh, which fetched it here, does
        // not ask VRChat for it again.
        readCache.Keep(VrchatReadCache.Key(accountId, VrchatReadCache.PublicProfile, userId), profile);
        // Held until the save: the next writer reads the bio this one stored and finds nothing new.
        using var held = await _profileLocks.AcquireAsync([userId], ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (profile is not null) await store.ApplyProfileAsync(db, userId, profile, _time.GetUtcNow(), ct);
        else if (await db.Users.FindAsync([userId], ct) is { } user) user.ProfileFetchedAt = _time.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    public async Task<World?> RefreshWorldAsync(string accountId, string worldId, CancellationToken ct)
    {
        var api = await sessions.Require(accountId).GetWorldAsync(worldId, ct);
        if (api is null) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var world = await store.UpsertWorldAsync(db, api, _time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        return world;
    }

    /// <summary>Read every favorite group and favorite from VRChat again, as the Favorites page's refresh does.</summary>
    public async Task SyncFavoritesAsync(string accountId, CancellationToken ct)
    {
        using var _ = await LockAsync(accountId, ct);
        await SyncFavoritesCoreAsync(accountId, ct);
    }

    private async Task SyncFavoritesCoreAsync(string accountId, CancellationToken ct)
    {
        var client = sessions.Require(accountId);
        var groups = await client.GetFavoriteGroupsAsync(ct);
        var favorites = await client.GetAllFavoritesAsync(ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await store.SyncFavoritesAsync(db, accountId, groups, favorites.DistinctBy(f => f.Id).ToList(), _time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);

        // The cards need names and pictures. Only these lists give them for avatars that are not public.
        var now = _time.GetUtcNow();
        var avatars = (await client.GetFavoriteAvatarsAsync(ct)).Where(a => a.Name != "???").DistinctBy(a => a.Id).ToList();
        var worlds = (await client.GetFavoriteWorldsAsync(ct)).DistinctBy(w => w.Id).ToList();
        await VrchatStore.PreloadAvatarsAsync(db, avatars.Select(a => a.Id), ct);
        await VrchatStore.PreloadWorldsAsync(db, worlds.Select(w => w.Id), ct);
        await VrchatStore.PreloadUsersAsync(db, avatars.Select(a => a.AuthorId).Concat(worlds.Select(w => w.AuthorId)), ct);
        foreach (var avatar in avatars)
            await store.UpsertAvatarAsync(db, avatar, now, ct);
        foreach (var world in worlds)
            await store.UpsertWorldAsync(db, world, now, ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task AddFavoriteAsync(string accountId, string type, string targetId, string group, CancellationToken ct)
    {
        var favorite = await sessions.Require(accountId).AddFavoriteAsync(type, targetId, group, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await store.UpsertFavoriteAsync(db, accountId, favorite, _time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task RemoveFavoriteAsync(string accountId, string targetId, CancellationToken ct)
    {
        try
        {
            await sessions.Require(accountId).RemoveFavoriteAsync(targetId, ct);
        }
        catch (VrchatApiException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // VRChat no longer has it (an unfriend drops it there, upstream issue 269): the stored copy goes too.
        }
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await db.Favorites.Where(f => f.OwnerUserId == accountId && f.TargetId == targetId).ExecuteDeleteAsync(ct);
    }

    public async Task AddLocalFavoriteAsync(string accountId, FavoriteType type, string targetId, string group, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        if (await db.LocalFavorites.AnyAsync(f => f.OwnerUserId == accountId && f.Type == type && f.GroupName == group && f.TargetId == targetId, ct)) return;
        var now = _time.GetUtcNow();
        await store.EnsureFavoriteTargetAsync(db, type, targetId, now, ct);
        db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = accountId, Type = type, GroupName = group, TargetId = targetId, CreatedAt = now });
        await db.SaveChangesAsync(ct);
    }

    public async Task<Avatar?> RefreshAvatarAsync(string accountId, string avatarId, CancellationToken ct)
    {
        var api = await sessions.Require(accountId).GetAvatarAsync(avatarId, ct);
        if (api is null) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var avatar = await store.UpsertAvatarAsync(db, api, _time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        return avatar;
    }

    public async Task<Group?> RefreshGroupAsync(string accountId, string groupId, CancellationToken ct)
    {
        var api = await sessions.Require(accountId).GetGroupAsync(groupId, true, ct);
        if (api is null) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var group = await store.UpsertGroupAsync(db, api, _time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        return group;
    }

    public async Task<Instance?> RefreshInstanceAsync(string accountId, string location, CancellationToken ct)
    {
        var api = await sessions.Require(accountId).GetInstanceAsync(location, ct);
        if (api is null) return null;
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var instance = await store.UpsertInstanceAsync(db, api, _time.GetUtcNow(), ct);
        await db.SaveChangesAsync(ct);
        return instance;
    }

    /// <summary>How long a stored group may go without its full record being read again, when the list shows no change.</summary>
    public static readonly TimeSpan GroupMaxAge = TimeSpan.FromDays(1);

    /// <summary>
    /// The listed groups whose full record (GET groups/{id}) is worth reading: ones never fetched,
    /// ones the account was not yet known to be in, ones whose list entry differs from what is stored
    /// (a rename, a new owner, a member joining) and ones not read for <see cref="GroupMaxAge"/>.
    /// Reading every group every hour was one request per group per hour for nothing; the original
    /// read them once at startup and then followed the pipeline's group events.
    /// </summary>
    private static async Task<List<string>> GroupsToFetchAsync(VrcxContext db, IReadOnlyList<LimitedUserGroup> groups, IReadOnlyDictionary<string, GroupBefore> member, DateTimeOffset now, CancellationToken ct)
    {
        var ids = groups.Select(g => g.GroupId).ToList();
        var stored = await db.Groups.AsNoTracking().Where(g => ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id, ct);
        return groups.Where(g => NeedsFullFetch(g, stored.GetValueOrDefault(g.GroupId), member.ContainsKey(g.GroupId), now)).Select(g => g.GroupId).Distinct().ToList();
    }

    internal static bool NeedsFullFetch(LimitedUserGroup listed, Group? stored, bool knownMember, DateTimeOffset now)
    {
        if (stored is null || stored.IsStub || stored.FetchedAt is not { } fetchedAt || !knownMember) return true;
        if (now - fetchedAt > GroupMaxAge) return true;
        static bool Same(string? a, string? b) => (a ?? "") == (b ?? "");
        // Compared as UpsertGroupAsync stores them, sanitized.
        return !Same(VrchatText.GroupName(stored.Name), VrchatText.GroupName(listed.Name))
            || !Same(stored.Description, VrchatText.ReplaceBioSymbolsOrNull(listed.Description))
            || !Same(stored.ShortCode, listed.ShortCode)
            || !Same(stored.Discriminator, listed.Discriminator)
            || !Same(stored.IconUrl, listed.IconUrl)
            || !Same(stored.BannerUrl, listed.BannerUrl)
            || !Same(stored.OwnerUserId, listed.OwnerId)
            || !Same(stored.Privacy, listed.Privacy)
            || stored.MemberCount != listed.MemberCount;
    }

    private async Task StoreFullGroupsAsync(string accountId, IReadOnlyList<VRCX.Vrchat.Models.Group> fetched, IReadOnlyDictionary<string, GroupBefore> before, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await VrchatStore.PreloadGroupsAsync(db, fetched.Select(g => g.Id), ct);
        await VrchatStore.PreloadUsersAsync(db, fetched.Select(g => g.OwnerId).Concat(fetched.Select(g => g.MyMember?.UserId)), ct);
        await VrchatStore.PreloadGroupRolesAsync(db, fetched.SelectMany(g => (g.Roles?.Select(r => r.Id) ?? []).Concat(g.MyMember?.RoleIds ?? [])), ct);
        await VrchatStore.PreloadMembershipsAsync(db, accountId, fetched.Where(g => g.MyMember?.UserId == accountId).Select(g => g.Id), ct);
        foreach (var full in fetched)
        {
            await store.UpsertGroupAsync(db, full, now, ct);
            if (before.TryGetValue(full.Id, out var old))
                await AddGroupChangesAsync(db, accountId, old, full, ct);
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>What the account's groups looked like before a sync, for the original's groupChange notices.</summary>
    private sealed record GroupBefore(string GroupId, string Name, string? IconUrl, string? OwnerUserId, IReadOnlyList<string> RoleIds);

    /// <summary>
    /// The account's open memberships of groups already fetched once. A group seen for the first time
    /// has nothing to compare with, as the original skips changes before currentUserGroupsInit.
    /// </summary>
    private static async Task<Dictionary<string, GroupBefore>> GroupSnapshotAsync(VrcxContext db, string accountId, CancellationToken ct)
    {
        var rows = await db.GroupMembers
            .Where(m => m.UserId == accountId && m.LeftAt == null && m.Group.FetchedAt != null)
            .Select(m => new { m.GroupId, m.Group.Name, m.Group.IconUrl, m.Group.OwnerUserId, Roles = m.Roles.Select(r => r.RoleId).ToList() })
            .ToListAsync(ct);
        return rows.ToDictionary(r => r.GroupId, r => new GroupBefore(r.GroupId, r.Name, r.IconUrl, r.OwnerUserId, r.Roles), StringComparer.Ordinal);
    }

    /// <summary>The original's applyGroup comparisons: name, owner, and the account's own roles.</summary>
    private async Task AddGroupChangesAsync(VrcxContext db, string accountId, GroupBefore old, VRCX.Vrchat.Models.Group full, CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        // The original's applyGroup sanitizes the incoming name before comparing it with the cached one.
        var name = VrchatText.GroupName(full.Name);
        void Notice(string message) => db.Notifications.Add(VrchatStore.GroupChangeNotice(accountId, full.Id, name, full.IconUrl, message, now));

        if (!string.IsNullOrEmpty(old.OwnerUserId) && !string.IsNullOrEmpty(full.OwnerId) && old.OwnerUserId != full.OwnerId)
        {
            var names = await db.Users.Where(u => u.Id == old.OwnerUserId || u.Id == full.OwnerId).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            Notice($"Owner changed from {names.GetValueOrDefault(old.OwnerUserId)} to {names.GetValueOrDefault(full.OwnerId)}");
        }
        // Older cached names can still contain VRChat's look-alike punctuation.
        var previousName = VrchatText.GroupName(old.Name);
        if (previousName.Length > 0 && name.Length > 0 && previousName != name)
            Notice($"Name changed from {previousName} to {name}");
        if (full.MyMember?.RoleIds is { } newRoles && !newRoles.ToHashSet(StringComparer.Ordinal).SetEquals(old.RoleIds))
        {
            var roleIds = old.RoleIds.Concat(newRoles).Distinct().ToList();
            var roleNames = await db.GroupRoles.Where(r => r.GroupId == full.Id && roleIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, r => r.Name, ct);
            foreach (var removed in old.RoleIds.Except(newRoles)) Notice($"Role {roleNames.GetValueOrDefault(removed, "")} removed");
            foreach (var added in newRoles.Except(old.RoleIds)) Notice($"Role {roleNames.GetValueOrDefault(added, "")} added");
        }
    }
}
