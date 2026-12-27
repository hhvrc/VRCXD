using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Locations;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Friends;

/// <summary>Where a friend is, as far as it may be told.</summary>
public enum FriendPlace
{
    Offline,
    /// <summary>On the website or the app, not in the game.</summary>
    Website,
    /// <summary>In the game, with nothing stored about where.</summary>
    Unknown,
    Private,
    Traveling,
    World,
    /// <summary>In the account's own instance.</summary>
    Here,
}

/// <summary>Whether the account could join a friend by what is stored. Even Likely says nothing about a free slot.</summary>
public enum FriendJoinable { No, Uncertain, Likely }

/// <summary>
/// A friend's place without its location tag. <see cref="WorldId"/> is for grouping;
/// <see cref="WorldName"/> is null when the world was never fetched. Both are where the friend is
/// going while they travel, and null for a private place.
/// </summary>
public sealed record FriendWhereabouts(
    string UserId, string DisplayName, UserState State, FriendPlace Place, string? WorldId, string? WorldName, string? InstanceType, DateTimeOffset? Since, FriendJoinable Joinable);

public sealed partial class FriendQueries
{
    /// <summary>
    /// Every current friend with where they are and whether the account could join them, by name.
    /// <paramref name="ownLocation"/> is the instance the account is in, if any. A private instance
    /// is never told: VRChat hides it from friends, but this server knows it when the friend is
    /// another account logged into it.
    /// </summary>
    public async Task<IReadOnlyList<FriendWhereabouts>> WhereaboutsAsync(string accountId, string? ownLocation, CancellationToken cancellationToken)
    {
        var friends = await ListFriendsAsync(accountId, cancellationToken);
        var own = VrchatLocation.Parse(ownLocation).InstanceLocation;
        var placed = friends.Select(f => (Friend: f, At: VrchatLocation.Parse(f.Location), To: VrchatLocation.Parse(f.TravelingToLocation)))
            .Select(p => (p.Friend, p.At, p.To, Place: PlaceOf(p.Friend, p.At, p.To, own))).ToList();

        var names = await LocationQueries.NamesAsync(db, placed.Select(p => Shown(p.Friend, p.Place, p.At, p.To)?.Tag), cancellationToken);
        var open = placed.Where(p => p.Place == FriendPlace.World).Select(p => p.At).ToList();
        var access = await AccessAsync(accountId, open, friends.Select(f => f.UserId), cancellationToken);

        return placed.Select(p =>
            {
                var shown = Shown(p.Friend, p.Place, p.At, p.To);
                var world = shown is null ? null : names.Worlds.GetValueOrDefault(shown.WorldId);
                return new FriendWhereabouts(p.Friend.UserId, p.Friend.DisplayName, p.Friend.State, p.Place, shown?.WorldId,
                    // A world not fetched yet is stored under its id.
                    world == shown?.WorldId ? null : world,
                    shown is { IsRealInstance: true } ? shown.AccessTypeName : null,
                    p.Place is FriendPlace.World or FriendPlace.Here ? p.Friend.LocationSince : null,
                    p.Place != FriendPlace.World ? FriendJoinable.No : p.Friend.PendingOffline ? FriendJoinable.Uncertain : access.Of(p.At));
            })
            .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.UserId, StringComparer.Ordinal)
            .ToList();
    }

    private static FriendPlace PlaceOf(FriendResponse friend, VrchatLocation at, VrchatLocation to, string own)
    {
        if (friend.State == UserState.Offline) return FriendPlace.Offline;
        if (friend.State == UserState.Active) return FriendPlace.Website;
        if (at.IsTraveling || to.IsRealInstance) return FriendPlace.Traveling;
        if (own.Length > 0 && at.InstanceLocation == own) return FriendPlace.Here;
        if (at.IsPrivate || (IsWorld(at) && Hidden(friend, at))) return FriendPlace.Private;
        return IsWorld(at) ? FriendPlace.World : FriendPlace.Unknown;
    }

    /// <summary>The location whose world may be named: where they are, or where they are going unless that is hidden.</summary>
    private static VrchatLocation? Shown(FriendResponse friend, FriendPlace place, VrchatLocation at, VrchatLocation to) => place switch
    {
        FriendPlace.World or FriendPlace.Here => at,
        FriendPlace.Traveling when IsWorld(to) && !Hidden(friend, to) => to,
        _ => null,
    };

    private static bool IsWorld(VrchatLocation location) => location.WorldId.StartsWith("wrld_", StringComparison.Ordinal);

    /// <summary>Invite and Invite+ instances, and anywhere at all under Ask Me and Do Not Disturb: VRChat tells friends none of them.</summary>
    private static bool Hidden(FriendResponse friend, VrchatLocation location) => location.AccessType == "private" || friend.Status is "ask me" or "busy";

    private sealed record InstanceAccess(string AccountId, HashSet<string> Friends, HashSet<string> Groups, HashSet<string> Closed, bool AgeVerified)
    {
        public FriendJoinable Of(VrchatLocation at)
        {
            if (!at.IsRealInstance) return FriendJoinable.Uncertain;
            if (Closed.Contains(at.InstanceLocation)) return FriendJoinable.No;
            var may = at.AccessType switch
            {
                "public" or "hidden" => FriendJoinable.Likely,
                // It takes the friends of its owner, not those of everybody in it.
                "friends" => at.OwnerUserId == AccountId || (at.OwnerUserId is { } owner && Friends.Contains(owner)) ? FriendJoinable.Likely : FriendJoinable.No,
                "group" => at.GroupAccessType switch
                {
                    "public" or "plus" => FriendJoinable.Likely,
                    "members" => at.GroupId is { } group && Groups.Contains(group) ? FriendJoinable.Likely : FriendJoinable.No,
                    _ => FriendJoinable.Uncertain,
                },
                _ => FriendJoinable.No,
            };
            return may == FriendJoinable.Likely && at.AgeGate && !AgeVerified ? FriendJoinable.Uncertain : may;
        }
    }

    /// <summary>What decides who may enter these instances. Each read is one query for all of them, left out when no instance asks for it.</summary>
    private async Task<InstanceAccess> AccessAsync(string accountId, IReadOnlyList<VrchatLocation> instances, IEnumerable<string> friendIds, CancellationToken cancellationToken)
    {
        var locations = instances.Where(l => l.IsRealInstance).Select(l => l.InstanceLocation).Distinct().ToList();
        List<string> closed = locations.Count == 0 ? [] : await db.Instances.AsNoTracking()
            .Where(i => locations.Contains(i.Location) && i.ClosedAt != null).Select(i => i.Location).ToListAsync(cancellationToken);
        var groupIds = instances.Where(l => l.GroupAccessType == "members").Select(l => l.GroupId).OfType<string>().Distinct().ToList();
        List<string> groups = groupIds.Count == 0 ? [] : await db.GroupMembers.AsNoTracking()
            .Where(m => m.UserId == accountId && m.LeftAt == null && m.MembershipStatus == GroupMemberStatusValues.Member && groupIds.Contains(m.GroupId))
            .Select(m => m.GroupId).ToListAsync(cancellationToken);
        var verified = instances.Any(l => l.AgeGate)
            && await db.Users.AsNoTracking().AnyAsync(u => u.Id == accountId && u.AgeVerificationStatus == "18+", cancellationToken);
        return new InstanceAccess(accountId, friendIds.ToHashSet(StringComparer.Ordinal), groups.ToHashSet(StringComparer.Ordinal), closed.ToHashSet(StringComparer.Ordinal), verified);
    }
}
