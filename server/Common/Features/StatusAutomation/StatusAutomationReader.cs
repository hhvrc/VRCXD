using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Services;
using VRCX.Common.Services.Automation;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.StatusAutomation;

/// <summary>
/// Reads what the rules are asked about from what the server already has: the account's instance
/// and who is in it as the Player List has them (<see cref="GameLogQueries.PlayerListAsync"/>, so
/// the game log where a PC ships one and the account's own location from VRChat where none does)
/// together with the friends VRChat's presence places in that instance, the friendships, the
/// favorites, and whether a PC of the account reports the game running. VRChat is never asked, and
/// the number of queries does not grow with the number of players.
/// </summary>
public sealed class StatusAutomationReader(DesktopClients desktops, IPresenceCache presence)
{
    /// <summary>The key prefix of a VRChat favorite world group, as the original's $groupKey ("world:worlds1").</summary>
    public const string WorldPrefix = "world:";

    public async Task<StatusRuleContext> ContextAsync(VrcxContext db, string accountId, StatusAutomationSettings settings, CancellationToken ct)
    {
        var clientIds = await db.GameLogClients.AsNoTracking().Where(c => c.AccountId == accountId).Select(c => c.ClientId).ToListAsync(ct);
        var gameRunning = desktops.IsPlaying(accountId) || clientIds.Any(id => desktops.Get(id) is { GameRunning: true });

        var list = await new GameLogQueries(db, presence, desktops).PlayerListAsync(accountId, ct);
        var location = VrchatLocation.Parse(list.Location);
        if (!location.IsRealInstance) return new StatusRuleContext { GameRunning = gameRunning };

        var present = list.Players.Select(p => p.UserId).ToHashSet(StringComparer.Ordinal);
        var friends = list.Players.Where(p => p.IsFriend).Select(p => p.UserId).ToList();
        // Whom VRChat's presence places here as well, as the instance's details count them: without a
        // PC's game log (on a headset) they are all the server knows of who is there. With one they
        // are in the list already, and nothing more is read.
        var placed = (await presence.GetOccupantsAsync(location.InstanceLocation, ct)).Select(o => o.UserId).Where(id => !present.Contains(id)).Distinct().ToArray();
        if (placed.Length > 0)
        {
            present.UnionWith(placed);
            friends.AddRange(await db.Friendships.AsNoTracking()
                .CurrentOf(accountId).Where(f => placed.Contains(f.FriendUserId))
                .Select(f => f.FriendUserId).Distinct().ToListAsync(ct));
        }
        var rules = settings.TimeRules.Concat(settings.ContextRules).ToList();

        var friendGroups = new HashSet<string>(StringComparer.Ordinal);
        if (friends.Count > 0 && rules.Any(r => r.Conditions.FriendGroups.Length > 0))
        {
            foreach (var name in await db.Favorites.AsNoTracking()
                .Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Friend && f.GroupName != null && friends.Contains(f.TargetId))
                .Select(f => f.GroupName!).Distinct().ToListAsync(ct))
                friendGroups.Add(FavoriteFriends.RemotePrefix + name);
            foreach (var name in await db.LocalFavorites.AsNoTracking()
                .Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Friend && friends.Contains(f.TargetId))
                .Select(f => f.GroupName).Distinct().ToListAsync(ct))
                friendGroups.Add(FavoriteFriends.LocalPrefix + name);
        }

        var worldGroups = new HashSet<string>(StringComparer.Ordinal);
        if (rules.Any(r => r.Conditions.WorldGroups.Length > 0))
        {
            var worldId = location.WorldId;
            foreach (var name in await db.Favorites.AsNoTracking()
                .Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.World && f.GroupName != null && f.TargetId == worldId)
                .Select(f => f.GroupName!).Distinct().ToListAsync(ct))
                worldGroups.Add(WorldPrefix + name);
            foreach (var name in await db.LocalFavorites.AsNoTracking()
                .Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.World && f.TargetId == worldId)
                .Select(f => f.GroupName).Distinct().ToListAsync(ct))
                worldGroups.Add(FavoriteFriends.LocalPrefix + name);
        }

        return new StatusRuleContext
        {
            GameRunning = gameRunning,
            Location = location.InstanceLocation,
            WorldId = location.WorldId,
            InstanceType = AccountAutomation.InstanceTypeKey(location),
            GroupId = location.GroupId,
            // The account is in its own instance, also when only VRChat's presence says where it is
            // and the list holds just the friends seen there.
            Players = present.Count + (present.Contains(accountId) ? 0 : 1),
            Friends = friends.Count,
            PresentUserIds = present,
            PresentFriendGroups = friendGroups,
            WorldGroups = worldGroups,
        };
    }
}
