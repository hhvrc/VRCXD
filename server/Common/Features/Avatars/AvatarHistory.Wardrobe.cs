using Microsoft.EntityFrameworkCore;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Avatars;

/// <summary>
/// An avatar the account has a tie to. Name is null when it was never stored; LastWornAt is only
/// known for the avatars in the history.
/// </summary>
public sealed record WardrobeAvatar(
    string Id, string? Name, string? AuthorName, bool IsOwn, bool IsCurrent, bool IsRecent, bool IsFavorite, bool IsLocalFavorite, DateTimeOffset? LastWornAt);

/// <summary>What the account wears, null when that is not known, and what it could wear.</summary>
public sealed record Wardrobe(WardrobeAvatar? Current, IReadOnlyList<WardrobeAvatar> Avatars);

public sealed partial class AvatarHistory
{
    private const int RecentAvatars = 100;

    /// <summary>
    /// The account's uploads, the avatars it wore last, its VRChat and local favorites and the one it
    /// wears, each once: the current one first, then the last worn, then by name. Only what is stored;
    /// unlike <see cref="OwnAvatars.ListAsync"/> this never asks VRChat for the uploads. Avatars it
    /// could not wear are left out of the list: hidden or deleted ones, other people's private ones,
    /// and ones whose name was never fetched.
    /// </summary>
    public async Task<Wardrobe> WardrobeAsync(string accountId, CancellationToken cancellationToken)
    {
        var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId)
            .Select(a => new { a.CurrentAvatarId, a.AvatarHistoryClearedAt }).FirstOrDefaultAsync(cancellationToken);
        if (account is null) return new Wardrobe(null, []);

        var after = account.AvatarHistoryClearedAt ?? DateTimeOffset.MinValue;
        var worn = await db.AvatarUsages.AsNoTracking()
            .Where(u => u.OwnerUserId == accountId && u.LastUsedAt > after)
            .OrderByDescending(u => u.LastUsedAt).Take(RecentAvatars)
            .Select(u => new { u.AvatarId, u.LastUsedAt })
            .ToDictionaryAsync(u => u.AvatarId, u => u.LastUsedAt, cancellationToken);
        var favorites = (await db.Favorites.AsNoTracking().Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Avatar)
            .Select(f => f.TargetId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
        var local = (await db.LocalFavorites.AsNoTracking().Where(f => f.OwnerUserId == accountId && f.Type == FavoriteType.Avatar)
            .Select(f => f.TargetId).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

        var ids = worn.Keys.Concat(favorites).Concat(local).Append(account.CurrentAvatarId).OfType<string>().Distinct().ToList();
        var stored = await db.Avatars.AsNoTracking().Where(a => a.AuthorId == accountId || ids.Contains(a.Id))
            .Select(a => new { a.Id, a.Name, a.AuthorId, a.AuthorName, a.ReleaseStatus })
            .ToListAsync(cancellationToken);

        var avatars = stored.Select(a => (
            Avatar: new WardrobeAvatar(
                a.Id, string.IsNullOrWhiteSpace(a.Name) || a.Name == a.Id ? null : a.Name, string.IsNullOrWhiteSpace(a.AuthorName) ? null : a.AuthorName,
                a.AuthorId == accountId, a.Id == account.CurrentAvatarId, worn.ContainsKey(a.Id), favorites.Contains(a.Id), local.Contains(a.Id),
                worn.TryGetValue(a.Id, out var at) ? at : null),
            Wearable: a.ReleaseStatus != "hidden" && (a.ReleaseStatus != "private" || a.AuthorId == accountId))).ToList();
        return new Wardrobe(
            avatars.Select(a => a.Avatar).FirstOrDefault(a => a.IsCurrent),
            avatars.Where(a => a.Wearable && a.Avatar.Name is not null).Select(a => a.Avatar)
                .OrderByDescending(a => a.IsCurrent).ThenByDescending(a => a.LastWornAt ?? DateTimeOffset.MinValue)
                .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenBy(a => a.Id, StringComparer.Ordinal).ToList());
    }
}
