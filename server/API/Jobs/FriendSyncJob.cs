using VRCX.API.Attributes;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;

namespace VRCX.API.Jobs;

/// <summary>
/// The original's 5-minute current user refresh for every live account. The friend list is diffed
/// again only when it is over an hour old (upstream PR 881: VRChat asked clients to poll less).
/// </summary>
[CronJob("*/5 * * * *")]
public sealed class FriendSyncJob(IAccountSessionManager sessions, IAccountSyncService sync, IHostApplicationLifetime lifetime, ILogger<FriendSyncJob> logger)
{
    public Task<int> Execute() =>
        LiveAccountSync.EachAsync(sessions, sync.RefreshCurrentUserAsync,
            (ex, accountId) => logger.LogError(ex, "Friend sync failed for {Account}", accountId), lifetime.ApplicationStopping);
}
