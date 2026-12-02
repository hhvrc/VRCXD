using VRCX.API.Attributes;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;

namespace VRCX.API.Jobs;

/// <summary>Pulls groups, favorites, moderations, notes and notifications for every live account.</summary>
[CronJob("7 * * * *")]
public sealed class FullSyncJob(IAccountSessionManager sessions, IAccountSyncService sync, IHostApplicationLifetime lifetime, ILogger<FullSyncJob> logger)
{
    public Task<int> Execute() =>
        LiveAccountSync.EachAsync(sessions, sync.SyncEverythingAsync,
            (ex, accountId) => logger.LogError(ex, "Full sync failed for {Account}", accountId), lifetime.ApplicationStopping);
}
