using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Services;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Users;

/// <summary>
/// The user dialog's tabs that are read live from VRChat. Each is kept for a short while, so a
/// dialog reopened on the same user does not ask again, and the dialog's refresh forgets them
/// (VrchatReadCache). The endpoints are in API/Controller/Users.
/// </summary>
public sealed class UserDialogReads(
    VrchatReadCache cache, IDbContextFactory<VrcxContext> dbFactory, VrchatStore store, GameLog.CurrentInstanceWriter instance, TimeProvider time, ILogger<UserDialogReads> logger)
{
    /// <summary>The user's bio, badges and the profile theme the dialog shows (the original's updateUserDialogProfile).</summary>
    public Task<PublicProfile?> PublicProfileAsync(VrchatApiClient client, string accountId, string userId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.PublicProfile, userId, () => client.GetPublicProfileAsync(userId, cancellationToken));

    /// <summary>How many friends and groups the account shares with the user.</summary>
    public Task<MutualCounts> MutualCountsAsync(VrchatApiClient client, string accountId, string userId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.MutualCounts, userId, () => client.GetMutualCountsAsync(userId, cancellationToken));

    /// <summary>
    /// The groups the user is in, as far as the account may see. A friend's are also stored, which is
    /// what Hot Worlds ranks groups by (ChartsService.GetPopularGroupsAsync) without asking VRChat.
    /// </summary>
    public Task<IReadOnlyList<LimitedUserGroup>> GroupsAsync(VrchatApiClient client, string accountId, string userId, CancellationToken cancellationToken) =>
        cache.DialogAsync(accountId, VrchatReadCache.UserGroups, userId, async () =>
        {
            var at = time.GetUtcNow();
            var groups = await client.GetUserGroupsWithRepresentationAsync(userId, cancellationToken);
            await StoreFriendGroupsAsync(accountId, userId, groups, at);
            return groups;
        });

    // The tab shows VRChat's answer whether or not it could be stored, and closing the tab does not stop it.
    private async Task StoreFriendGroupsAsync(string accountId, string userId, IReadOnlyList<LimitedUserGroup> groups, DateTimeOffset at)
    {
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(CancellationToken.None);
            if (!await db.Friendships.CurrentOf(accountId).AnyAsync(f => f.FriendUserId == userId, CancellationToken.None)) return;
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await store.SyncFriendGroupsAsync(db, userId, groups, at, CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            instance.MembershipsChanged(userId);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Groups of {Friend} could not be stored", userId);
        }
    }
}
