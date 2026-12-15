using VRCX.Common.Services;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Users;

/// <summary>
/// The user dialog's tabs that are read live from VRChat. Each is kept for a short while, so a
/// dialog reopened on the same user does not ask again, and the dialog's refresh forgets them
/// (VrchatReadCache). The endpoints are in API/Controller/Users.
/// </summary>
public sealed class UserDialogReads(VrchatReadCache cache)
{
    /// <summary>The user's bio, badges and the profile theme the dialog shows (the original's updateUserDialogProfile).</summary>
    public Task<PublicProfile?> PublicProfileAsync(VrchatApiClient client, string accountId, string userId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.PublicProfile, userId, () => client.GetPublicProfileAsync(userId, cancellationToken));

    /// <summary>How many friends and groups the account shares with the user.</summary>
    public Task<MutualCounts> MutualCountsAsync(VrchatApiClient client, string accountId, string userId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.MutualCounts, userId, () => client.GetMutualCountsAsync(userId, cancellationToken));

    /// <summary>The groups the user is in, as far as the account may see.</summary>
    public Task<IReadOnlyList<LimitedUserGroup>> GroupsAsync(VrchatApiClient client, string accountId, string userId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.UserGroups, userId, () => client.GetUserGroupsWithRepresentationAsync(userId, cancellationToken));
}
