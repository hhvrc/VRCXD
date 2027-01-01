using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Common.Services;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Profile;

/// <summary>
/// The stored copy of an account's own profile, kept in step with what the profile endpoints just
/// read from or changed on VRChat. Those endpoints forward to VRChat (API/Controller/Profile); this
/// is the part of them that is this server's own.
/// </summary>
public sealed class ProfileStore(VrcxContext db, VrchatStore store, CurrentUserCache currentUsers, VrchatReadCache cache)
{
    /// <summary>
    /// The profile as VRChat last sent it, while it is under a minute old, or null. GET me and the
    /// New Instance dialog answer from it so the sidebar's own row does not ask VRChat each time.
    /// </summary>
    public CurrentUser? KeptCurrentUser(string accountId) => currentUsers.Get(accountId);

    /// <summary>The instances of the groups the account is in, kept for a short while like the dialogs' other reads.</summary>
    public Task<IReadOnlyList<VRCX.Vrchat.Models.Instance>> GroupInstancesAsync(VrchatApiClient client, string accountId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.GroupInstances, "", () => client.GetUserGroupInstancesAsync(accountId, cancellationToken));

    /// <summary>Stores the account as VRChat just returned it (auth/user).</summary>
    public async Task StoreAsync(CurrentUser me, CancellationToken cancellationToken)
    {
        await store.UpsertCurrentUserAsync(db, me, cancellationToken);
        // The mutual graph reads the opt-out from the account row. Without this only the next
        // friend sync would carry a change made on the user page, and the graph's "enable sharing,
        // then fetch" (upstream 8bccac4e) would still find the account opted out.
        if (await db.Accounts.FindAsync([me.Id], cancellationToken) is { } account)
            account.SharedConnectionsOptOut = me.HasSharedConnectionsOptOut;
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>VRChat changed one of the account's badges (hidden or showcased): the stored profile follows.</summary>
    public async Task BadgeChangedAsync(string accountId, string badgeId, Badge badge, CancellationToken cancellationToken)
    {
        if (await db.Users.FindAsync([accountId], cancellationToken) is not { } me) return;
        me.Badges = me.Badges.Select(b => b.BadgeId == badgeId ? b with { Hidden = badge.Hidden, Showcased = badge.Showcased, UpdatedAt = badge.UpdatedAt ?? b.UpdatedAt } : b).ToList();
        await db.SaveChangesAsync(cancellationToken);
    }
}
