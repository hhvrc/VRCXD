using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using VRCX.Common.Services.Automation;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Common.Services;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Instances;

/// <summary>An instance as VRChat sends it, with what this server adds to it.</summary>
public sealed record LiveInstance(JsonElement Instance, IReadOnlyList<string>? GroupPermissions, bool InThisInstance, DateTimeOffset? LastJoinedAt);

/// <summary>
/// What is stored that the instance endpoints show beside VRChat's live answer. Read only. The
/// instance endpoints mostly forward to VRChat (API/Controller/Instances).
/// </summary>
public sealed class InstanceQueries(VrcxContext db, InstanceQueues queues, VrchatReadCache cache, AccountAutomation automation)
{
    /// <summary>The instance join queues the account is waiting in, oldest first (the original's queuedInstances).</summary>
    public IReadOnlyList<QueuedInstance> QueuedBy(string accountId) => queues.List(accountId);

    /// <summary>
    /// VRChat's instance, kept for a short while, with the account's permissions in the group that
    /// owns it, whether the game log has the account in it, and when it last joined.
    /// </summary>
    public async Task<LiveInstance> LiveAsync(VrchatApiClient client, string accountId, string location, bool refresh, CancellationToken cancellationToken)
    {
        var (instance, permissions) = await cache.GetOrFetchAsync(VrchatReadCache.Key(accountId, VrchatReadCache.InstanceLive, location), VrchatReadCache.LiveInstanceTtl, async () =>
        {
            var json = await client.GetInstanceJsonAsync(location, cancellationToken);
            var owner = json.TryGetProperty("ownerId", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            IReadOnlyList<string>? held = null;
            if (owner?.StartsWith("grp_", StringComparison.Ordinal) == true)
                held = (await client.GetGroupPermissionsAsync(accountId, cancellationToken)).TryGetValue(owner, out var list) ? list : [];
            return (json, held);
        }, fresh: refresh);
        var here = await automation.GameLocationAsync(accountId, cancellationToken);
        var lastJoined = await LastJoinedAsync(accountId, location, cancellationToken);
        return new LiveInstance(instance, permissions, here is not null && here == location, lastJoined);
    }

    /// <summary>When the account's game log last saw it join this instance in the past week, or null.</summary>
    public Task<DateTimeOffset?> LastJoinedAsync(string accountId, string location, CancellationToken cancellationToken)
    {
        var weekAgo = DateTimeOffset.UtcNow.AddDays(-7);
        return db.InstanceVisits.AsNoTracking()
            .Where(v => v.UserId == accountId && v.Source == VisitSource.GameLog && v.InstanceLocation == location && v.JoinedAt > weekAgo)
            .MaxAsync(v => (DateTimeOffset?)v.JoinedAt, cancellationToken);
    }

    /// <summary>The stored banner of a group, which an instance announcement shows when it is given no picture.</summary>
    public Task<string?> GroupBannerAsync(string groupId, CancellationToken cancellationToken) =>
        db.Groups.AsNoTracking().Where(g => g.Id == groupId).Select(g => g.BannerUrl).FirstOrDefaultAsync(cancellationToken);
}
