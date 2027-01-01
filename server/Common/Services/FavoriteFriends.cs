using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Accounts;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Services;

/// <summary>One friend in one favorite group: VRChat's, or a local one.</summary>
public sealed record FavoriteFriendMembership(string OwnerUserId, string TargetId, string? GroupName, bool Local);

/// <summary>
/// The original's allFavoriteFriendIds: who counts as a favorite friend (VIP) across the app. The
/// Social tab's Favorite Friends Groups setting picks which groups count: VRChat groups as
/// "friend:group_N", local groups as "local:Name"; nothing selected means every group.
/// </summary>
public static class FavoriteFriends
{
    public const string LocalPrefix = "local:";
    public const string RemotePrefix = "friend:";

    /// <summary>Whether this names a group as the pickers do: "friend:group_N" or "local:Name".</summary>
    public static bool IsGroupKey(string? key) => key is not null
        && ((key.StartsWith(RemotePrefix, StringComparison.Ordinal) && key.Length > RemotePrefix.Length)
            || (key.StartsWith(LocalPrefix, StringComparison.Ordinal) && key.Length > LocalPrefix.Length));

    public static IQueryable<string> Ids(VrcxContext db, string accountId, string[]? groups)
    {
        groups ??= [];
        var remote = db.Favorites.AsNoTracking().Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Friend);
        var local = db.LocalFavorites.AsNoTracking().Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Friend);
        if (groups.Length > 0)
        {
            var remoteGroups = groups.Where(g => g.StartsWith(RemotePrefix, StringComparison.Ordinal)).Select(g => g[RemotePrefix.Length..]).ToArray();
            var localGroups = groups.Where(g => g.StartsWith(LocalPrefix, StringComparison.Ordinal)).Select(g => g[LocalPrefix.Length..]).ToArray();
            // As the original since upstream #1907: once any group is picked, only the picked groups
            // count, so picking only local groups leaves out every VRChat group.
            remote = remote.Where(f => f.GroupName != null && remoteGroups.Contains(f.GroupName));
            local = local.Where(f => localGroups.Contains(f.GroupName));
        }
        return remote.Select(f => f.TargetId).Concat(local.Select(f => f.TargetId));
    }

    /// <summary>
    /// Which favorite groups these users are in, for each of the accounts, in one read: for a caller
    /// that asks about several choices of groups at once (<see cref="Counts"/>).
    /// </summary>
    public static IQueryable<FavoriteFriendMembership> Memberships(VrcxContext db, string[] accountIds, string[] userIds) =>
        db.Favorites.AsNoTracking()
            .Where(f => accountIds.Contains(f.OwnerUserId) && f.Type == FavoriteType.Friend && userIds.Contains(f.TargetId))
            .Select(f => new { f.OwnerUserId, f.TargetId, f.GroupName, Local = false })
            .Concat(db.LocalFavorites.AsNoTracking()
                .Where(f => accountIds.Contains(f.OwnerUserId) && f.Type == FavoriteType.Friend && userIds.Contains(f.TargetId))
                .Select(f => new { f.OwnerUserId, f.TargetId, GroupName = (string?)f.GroupName, Local = true }))
            .Select(f => new FavoriteFriendMembership(f.OwnerUserId, f.TargetId, f.GroupName, f.Local));

    /// <summary>Whether being in this group makes a favorite friend under the picked groups, by the rule of <see cref="Ids"/>.</summary>
    public static bool Counts(FavoriteFriendMembership membership, string[] groups) =>
        groups.Length == 0 || (membership.GroupName is { } name && groups.Contains((membership.Local ? LocalPrefix : RemotePrefix) + name));

    /// <summary>
    /// Friends in exactly these groups (the Auto Status and auto-accept pickers): "friend:group_N" or
    /// "local:Name". A bare "group_N", as stored before the keys matched the original's, counts as a VRChat group.
    /// </summary>
    public static IQueryable<string> InGroups(VrcxContext db, string accountId, IEnumerable<string> groups)
    {
        var keys = groups.ToArray();
        var remoteGroups = keys.Where(g => !g.StartsWith(LocalPrefix, StringComparison.Ordinal))
            .Select(g => g.StartsWith(RemotePrefix, StringComparison.Ordinal) ? g[RemotePrefix.Length..] : g).ToArray();
        var localGroups = keys.Where(g => g.StartsWith(LocalPrefix, StringComparison.Ordinal)).Select(g => g[LocalPrefix.Length..]).ToArray();
        return db.Favorites.AsNoTracking()
            .Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Friend && f.GroupName != null && remoteGroups.Contains(f.GroupName))
            .Select(f => f.TargetId)
            .Concat(db.LocalFavorites.AsNoTracking()
                .Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Friend && localGroups.Contains(f.GroupName))
                .Select(f => f.TargetId));
    }

    /// <summary>Everyone in any friend favorite group, VRChat's or local (the original's "All Favorites").</summary>
    public static IQueryable<string> All(VrcxContext db, string accountId) => Ids(db, accountId, []);

    public static async Task<HashSet<string>> IdSetAsync(VrcxContext db, string accountId, CancellationToken ct)
    {
        return (await Ids(db, accountId, await GroupsAsync(db, accountId, ct)).ToListAsync(ct)).ToHashSet();
    }

    /// <summary>The setting. The settings column is one converted JSON value, so the whole record is read.</summary>
    public static async Task<string[]> GroupsAsync(VrcxContext db, string accountId, CancellationToken ct) =>
        (await db.SettingsOfAsync(accountId, ct))?.FavoriteFriendGroups ?? [];
}
