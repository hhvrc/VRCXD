using System.Net;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Notifications;

/// <summary>The original's fetchAllNotifications, shared by login, pipeline recovery and the Notifications page.</summary>
public sealed class NotificationRefresh(IDbContextFactory<VrcxContext> dbFactory, VrchatStore store,
    NotificationWriter writer, NotificationRefreshGate gate, TimeProvider time)
{
    private const int PageSize = 100;
    private const int Pages = 50;

    public Task FetchAsync(VrchatApiClient client, string accountId, CancellationToken ct) =>
        gate.RunAsync(accountId, async () =>
        {
            try
            {
                await FetchPagesAsync(client, accountId, Pages, ct);
                return true;
            }
            catch (VrchatApiException e) when (e.StatusCode == HttpStatusCode.TooManyRequests)
            {
                gate.RateLimited(accountId);
                throw;
            }
        }, () => false, ct);

    // The hourly sync keeps its two reads and cannot infer answered requests from a partial list.
    public Task FetchRecentAsync(VrchatApiClient client, string accountId, CancellationToken ct) =>
        FetchPagesAsync(client, accountId, 1, ct);

    private static async Task<List<T>> PagesAsync<T>(int limit, Func<int, Task<IReadOnlyList<T>>> fetch)
    {
        var result = new List<T>();
        for (var page = 0; page < limit; page++)
        {
            var rows = await fetch(page * PageSize);
            result.AddRange(rows);
            if (rows.Count < PageSize) break;
        }
        return result;
    }

    private async Task FetchPagesAsync(VrchatApiClient client, string accountId, int limit, CancellationToken ct)
    {
        var v1 = await PagesAsync(limit, offset => client.GetNotificationsAsync(PageSize, offset, false, ct));
        var v2 = await PagesAsync(limit, offset => client.GetNotificationsV2Async(PageSize, offset, ct));
        var ignored = limit == 1 ? [] : await PagesAsync(limit, offset => client.GetNotificationsAsync(PageSize, offset, true, ct));

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var now = time.GetUtcNow();
        var all = v1.Concat(ignored);
        await VrchatStore.PreloadNotificationsAsync(db, accountId, all.Select(n => n.Id).Concat(v2.Select(n => n.Id)), ct);
        await VrchatStore.PreloadUsersAsync(db, all.Select(n => n.SenderUserId).Concat(v2.Select(n => n.SenderUserId)), ct);
        foreach (var n in v1) await store.UpsertNotificationAsync(db, accountId, n, now, ct);
        foreach (var n in v2) await store.UpsertNotificationAsync(db, accountId, n, now, ct);
        foreach (var n in ignored) await store.UpsertNotificationAsync(db, accountId, n with { Type = "ignoredFriendRequest" }, now, ct);
        await db.SaveChangesAsync(ct);

        // At the page cap, a request missing from the result could still be on the next page.
        if (limit == Pages && v1.Count < Pages * PageSize && ignored.Count < Pages * PageSize)
        {
            var requests = v1.Where(n => n.Type == "friendRequest").Select(n => n.Id).Concat(ignored.Select(n => n.Id)).ToHashSet();
            await writer.HideAnsweredRequestsAsync(db, accountId, requests, ct);
        }
    }
}
