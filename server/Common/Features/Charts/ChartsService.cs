using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Charts;

/// <summary>One stay in an instance, as the Instance Activity chart draws it.</summary>
public sealed class ActivityVisit
{
    public required long Id { get; init; }
    public required string UserId { get; init; }
    public required string DisplayName { get; init; }
    public required string Location { get; init; }
    public required string WorldName { get; init; }
    public required DateTimeOffset JoinedAt { get; init; }
    public required DateTimeOffset LeftAt { get; init; }
    /// <summary>Milliseconds between joining and leaving.</summary>
    public required long Time { get; init; }
    /// <summary>Null for the account itself.</summary>
    public bool? IsFriend { get; init; }
    public bool? IsFavorite { get; init; }
}

public sealed class InstanceActivity
{
    /// <summary>The account's own stays in the range, in join order.</summary>
    public required IReadOnlyList<ActivityVisit> CurrentUserData { get; init; }
    /// <summary>Everyone's stays in the instances the account was in, grouped by instance location.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<ActivityVisit>> DetailData { get; init; }
}

public sealed class HotWorld
{
    public required string WorldId { get; init; }
    public required string WorldName { get; init; }
    public required int VisitCount { get; init; }
    public required int UniqueFriends { get; init; }
    public required DateTimeOffset LastVisited { get; init; }
    /// <summary>rising, cooling or stable: unique friends in the second half of the period against the first.</summary>
    public required string Trend { get; init; }
}

public sealed class HotWorldFriend
{
    public required string UserId { get; init; }
    public required string DisplayName { get; init; }
    public required int VisitCount { get; init; }
    public required DateTimeOffset LastVisit { get; init; }
}

/// <summary>A group the account's friends are in or were in the instances of, as Hot Worlds ranks them (upstream #1980).</summary>
public sealed class PopularGroup
{
    public required string GroupId { get; init; }
    public required string GroupName { get; init; }
    /// <summary>The friends known to be members and the ones seen in the group's instances, each once.</summary>
    public required int UniqueFriends { get; init; }
    /// <summary>How many of them are known to be members.</summary>
    public required int MemberCount { get; init; }
    /// <summary>How often friends moved into the group's instances over the period.</summary>
    public required int VisitCount { get; init; }
}

public sealed class PopularGroupFriend
{
    public required string UserId { get; init; }
    public required string DisplayName { get; init; }
    /// <summary>Known to be a member. False says only that no answer has shown it: a visit is not a membership.</summary>
    public required bool IsMember { get; init; }
    public required int VisitCount { get; init; }
}

/// <summary>
/// The queries behind the Charts pages. Instance activity comes from the game log's instance
/// visits (the original's gamelog_join_leave); hot worlds from friends' moves between
/// instances (the original's feed_gps).
/// </summary>
public sealed class ChartsService(IDbContextFactory<VrcxContext> dbFactory, TimeProvider time)
{
    /// <summary>When the account's game-log stays ended: the dates the activity chart can show.</summary>
    public async Task<IReadOnlyList<DateTimeOffset>> GetActivityDatesAsync(string accountId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await db.InstanceVisits.AsNoTracking()
            .Where(v => v.UserId == accountId && v.Source == VisitSource.GameLog && v.LeftAt != null)
            .Select(v => v.LeftAt!.Value)
            .ToListAsync(ct);
    }

    public async Task<InstanceActivity> GetInstanceActivityAsync(string accountId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        // A stay can cover the entire selected day. Both charts use the same intersection
        // with the requested interval, including when a log was imported after a long gap.
        var own = await db.InstanceVisits.AsNoTracking()
            .Where(v => v.UserId == accountId && v.Source == VisitSource.GameLog && v.LeftAt != null)
            .Where(v => v.JoinedAt < to && v.LeftAt > from)
            .OrderBy(v => v.JoinedAt)
            .Select(v => new { v.Id, v.UserId, v.User.DisplayName, v.InstanceLocation, WorldName = v.Instance.World.Name, v.JoinedAt, LeftAt = v.LeftAt!.Value })
            .ToListAsync(ct);
        var locations = own.Select(v => v.InstanceLocation).Distinct().ToList();

        // Everyone's stays there while the account was: another account's PC may have logged the
        // same instance at another time (GameLogScope).
        var detail = locations.Count == 0 ? [] : await db.InstanceVisits.AsNoTracking()
            .Where(v => v.Source == VisitSource.GameLog && v.LeftAt != null && locations.Contains(v.InstanceLocation))
            .SeenBy(db.InstanceVisits, accountId)
            .Where(v => v.JoinedAt < to && v.LeftAt > from)
            .OrderBy(v => v.JoinedAt)
            .Select(v => new { v.Id, v.UserId, v.User.DisplayName, v.InstanceLocation, WorldName = v.Instance.World.Name, v.JoinedAt, LeftAt = v.LeftAt!.Value })
            .ToListAsync(ct);

        var friendIds = (await db.Friendships.AsNoTracking().Where(f => f.OwnerUserId == accountId).Select(f => f.FriendUserId).ToListAsync(ct)).ToHashSet();
        var favoriteIds = await FavoriteFriends.IdSetAsync(db, accountId, ct);

        ActivityVisit Map(long id, string userId, string displayName, string location, string worldName, DateTimeOffset joined, DateTimeOffset left)
        {
            if (joined < from) joined = from;
            if (left > to) left = to;
            return new ActivityVisit
            {
                Id = id, UserId = userId, DisplayName = displayName, Location = location, WorldName = worldName,
                JoinedAt = joined, LeftAt = left, Time = Math.Max(0, (long)(left - joined).TotalMilliseconds),
                IsFriend = userId == accountId ? null : friendIds.Contains(userId) || favoriteIds.Contains(userId),
                IsFavorite = userId == accountId ? null : favoriteIds.Contains(userId),
            };
        }

        return new InstanceActivity
        {
            CurrentUserData = own.Select(v => Map(v.Id, v.UserId, v.DisplayName, v.InstanceLocation, v.WorldName, v.JoinedAt, v.LeftAt)).ToList(),
            DetailData = detail.GroupBy(v => v.InstanceLocation).ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<ActivityVisit>)g.Select(v => Map(v.Id, v.UserId, v.DisplayName, v.InstanceLocation, v.WorldName, v.JoinedAt, v.LeftAt)).ToList()),
        };
    }

    public async Task<IReadOnlyList<HotWorld>> GetHotWorldsAsync(string accountId, int days, int limit, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var since = now.AddDays(-days);
        var half = now.AddDays(-Math.Floor(days / 2.0));
        var friendIds = db.Friendships.Where(f => f.OwnerUserId == accountId).Select(f => f.FriendUserId);
        var moves = db.PresenceEvents.AsNoTracking()
            .Where(e => e.Kind == PresenceKind.Location && e.InstanceLocation != null && e.At >= since && friendIds.Contains(e.UserId));

        var top = await moves
            .GroupBy(e => new { e.Instance!.WorldId, WorldName = e.Instance.World.Name })
            .Select(g => new
            {
                g.Key.WorldId, g.Key.WorldName,
                VisitCount = g.Count(),
                UniqueFriends = g.Select(e => e.UserId).Distinct().Count(),
                LastVisited = g.Max(e => e.At),
            })
            .OrderByDescending(x => x.UniqueFriends).ThenByDescending(x => x.VisitCount)
            .Take(Math.Clamp(limit, 1, 200))
            .ToListAsync(ct);
        if (top.Count == 0) return [];

        var worldIds = top.Select(t => t.WorldId).ToList();
        var older = await moves.Where(e => e.At < half && worldIds.Contains(e.Instance!.WorldId))
            .GroupBy(e => e.Instance!.WorldId).Select(g => new { WorldId = g.Key, Unique = g.Select(e => e.UserId).Distinct().Count() })
            .ToDictionaryAsync(x => x.WorldId, x => x.Unique, ct);
        var recent = await moves.Where(e => e.At >= half && worldIds.Contains(e.Instance!.WorldId))
            .GroupBy(e => e.Instance!.WorldId).Select(g => new { WorldId = g.Key, Unique = g.Select(e => e.UserId).Distinct().Count() })
            .ToDictionaryAsync(x => x.WorldId, x => x.Unique, ct);

        return top.Select(t =>
        {
            var o = older.GetValueOrDefault(t.WorldId);
            var r = recent.GetValueOrDefault(t.WorldId);
            return new HotWorld
            {
                WorldId = t.WorldId, WorldName = t.WorldName, VisitCount = t.VisitCount, UniqueFriends = t.UniqueFriends, LastVisited = t.LastVisited,
                Trend = r > o ? "rising" : r < o ? "cooling" : "stable",
            };
        }).ToList();
    }

    public async Task<IReadOnlyList<HotWorldFriend>> GetHotWorldFriendsAsync(string accountId, string worldId, int days, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        var friendIds = db.Friendships.Where(f => f.OwnerUserId == accountId).Select(f => f.FriendUserId);
        return await db.PresenceEvents.AsNoTracking()
            .Where(e => e.Kind == PresenceKind.Location && e.Instance != null && e.Instance.WorldId == worldId && e.At >= since && friendIds.Contains(e.UserId))
            .GroupBy(e => new { e.UserId, e.User.DisplayName })
            .Select(g => new HotWorldFriend { UserId = g.Key.UserId, DisplayName = g.Key.DisplayName, VisitCount = g.Count(), LastVisit = g.Max(e => e.At) })
            .OrderByDescending(f => f.VisitCount)
            .ToListAsync(ct);
    }

    /// <summary>
    /// The groups most of the account's current friends are in, or were in the instances of over the
    /// last days, from what is stored. Upstream #1980 asks VRChat for every friend's groups; here the
    /// memberships are the ones an answer somebody asked for has shown (UserDialogReads.GroupsAsync,
    /// GroupDiscovery) or an account of this server has synced, and the visits are the friends' moves.
    /// </summary>
    public async Task<IReadOnlyList<PopularGroup>> GetPopularGroupsAsync(string accountId, int days, int limit, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await FriendGroups(db, accountId, time.GetUtcNow().AddDays(-days))
            .GroupBy(s => new { s.GroupId, s.GroupName })
            .Select(g => new
            {
                g.Key.GroupId, g.Key.GroupName,
                Friends = g.Select(s => s.UserId).Distinct().Count(),
                Members = g.Count(s => s.IsMember),
                Visits = g.Count(s => !s.IsMember),
            })
            .OrderByDescending(g => g.Friends).ThenByDescending(g => g.Members).ThenBy(g => g.GroupName).ThenBy(g => g.GroupId)
            .Take(Math.Clamp(limit, 1, 200))
            .Select(g => new PopularGroup { GroupId = g.GroupId, GroupName = g.GroupName, UniqueFriends = g.Friends, MemberCount = g.Members, VisitCount = g.Visits })
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PopularGroupFriend>> GetPopularGroupFriendsAsync(string accountId, string groupId, int days, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await FriendGroups(db, accountId, time.GetUtcNow().AddDays(-days))
            .Where(s => s.GroupId == groupId)
            .GroupBy(s => new { s.UserId, s.DisplayName })
            .Select(g => new { g.Key.UserId, g.Key.DisplayName, Members = g.Count(s => s.IsMember), Visits = g.Count(s => !s.IsMember) })
            .OrderBy(f => f.DisplayName.ToLower()).ThenBy(f => f.UserId)
            .Select(f => new PopularGroupFriend { UserId = f.UserId, DisplayName = f.DisplayName, IsMember = f.Members > 0, VisitCount = f.Visits })
            .ToListAsync(ct);
    }

    private sealed class FriendGroup
    {
        public required string GroupId { get; init; }
        public required string GroupName { get; init; }
        public required string UserId { get; init; }
        public required string DisplayName { get; init; }
        /// <summary>A membership, of which a friend has one per group; otherwise one visit.</summary>
        public required bool IsMember { get; init; }
    }

    /// <summary>
    /// What ties the account's current friends to groups. The rows are shared by the accounts of the
    /// server and do not say whose session brought them, so only what VRChat would show this account
    /// counts: a friend who is an account here has their hidden groups stored too, a private group is
    /// only its members' to see, and so is where a friend is while they are in a members-only instance.
    /// </summary>
    private static IQueryable<FriendGroup> FriendGroups(VrcxContext db, string accountId, DateTimeOffset since)
    {
        const string member = Vrchat.Models.GroupMemberStatusValues.Member;
        var friendIds = db.Friendships.CurrentOf(accountId).Select(f => f.FriendUserId);
        var mine = db.GroupMembers.Where(m => m.UserId == accountId && m.LeftAt == null && m.MembershipStatus == member).Select(m => m.GroupId);
        var memberships = db.GroupMembers.AsNoTracking()
            .Where(m => m.LeftAt == null && m.MembershipStatus == member && (m.Visibility == "visible" || m.Visibility == "friends") && friendIds.Contains(m.UserId))
            .Where(m => m.Group.Privacy != "private" || mine.Contains(m.GroupId))
            .Select(m => new FriendGroup { GroupId = m.GroupId, GroupName = m.Group.Name, UserId = m.UserId, DisplayName = m.User.DisplayName, IsMember = true });
        var visits = db.PresenceEvents.AsNoTracking()
            .Where(e => e.Kind == PresenceKind.Location && e.At >= since && friendIds.Contains(e.UserId)
                && e.Instance!.Type == InstanceAccessType.Group && e.Instance.GroupId != null)
            .Where(e => ((e.Instance!.GroupAccessType == "public" || e.Instance.GroupAccessType == "plus") && e.Instance.Group!.Privacy != "private")
                || mine.Contains(e.Instance.GroupId!))
            .Select(e => new FriendGroup { GroupId = e.Instance!.GroupId!, GroupName = e.Instance.Group!.Name, UserId = e.UserId, DisplayName = e.User.DisplayName, IsMember = false });
        return memberships.Concat(visits);
    }
}
