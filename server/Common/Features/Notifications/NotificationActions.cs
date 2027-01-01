using System.Net;
using Microsoft.Extensions.Logging;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Problems;
using VRCX.Common.Errors;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Notifications;

public sealed record InviteReply(bool Hidden);

/// <summary>
/// What the Notifications page does to a notification, done on VRChat with the account's own
/// session and then recorded here. Nothing removes a row: declining marks it hidden, and deleting
/// from the log only takes it off the page. A method returns null when it worked, else the problem
/// to answer with.
/// </summary>
public sealed class NotificationActions(VrcxContext db, AccountSessionRunner runner, VrchatStore store, NotificationRefresh refresh, NotificationWriter writer, TimeProvider time, ILogger<NotificationActions> logger)
{
    /// <summary>
    /// Fetches every notification and ignored friend request from VRChat again. A refresh asked for
    /// while one runs, or while the account backs off after a 429, does nothing and still succeeds.
    /// </summary>
    public Task<VrcxProblem?> RefreshAsync(string accountId, CancellationToken ct) =>
        runner.RunAsync(accountId, client => refresh.FetchAsync(client, accountId, ct), ct);

    /// <summary>How many rows "mark all seen" tells VRChat about before it saves them.</summary>
    private const int SeenPerSave = 10;

    /// <summary>
    /// Tells VRChat the unseen notifications have been seen, one at a time as the original's
    /// processSeeQueue does. They are saved as it goes, so open pages see them clear and a failure
    /// partway keeps the ones VRChat already has.
    /// </summary>
    public Task<VrcxProblem?> SeeAllAsync(string accountId, CancellationToken ct) =>
        runner.RunAsync(accountId, async client =>
        {
            var unseen = await db.Notifications.Where(n => n.OwnerUserId == accountId && !n.Seen && !n.Hidden).ToListAsync(ct);
            try
            {
                foreach (var rows in unseen.Chunk(SeenPerSave))
                {
                    foreach (var row in rows)
                    {
                        await SeeOnVrchatAsync(client, row, ct);
                        row.Seen = true;
                    }
                    await db.SaveChangesAsync(ct);
                }
            }
            catch
            {
                // Also when the request was given up on: VRChat has these either way.
                await db.SaveChangesAsync(CancellationToken.None);
                throw;
            }
        }, ct);

    /// <summary>
    /// Tells VRChat one notification has been seen, as the notification center does for each one it
    /// showed. One that is already seen needs no session and no call.
    /// </summary>
    public async Task<VrcxProblem?> SeeAsync(string accountId, string notificationId, CancellationToken ct)
    {
        var row = await db.Notifications.FirstOrDefaultAsync(n => n.OwnerUserId == accountId && n.Id == notificationId, ct);
        if (row is null) return AccountError.NotificationNotFound;
        if (row.Seen) return null;
        return await runner.RunAsync(accountId, async client =>
        {
            await SeeOnVrchatAsync(client, row, ct);
            row.Seen = true;
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    private static async Task SeeOnVrchatAsync(VrchatApiClient client, Notification row, CancellationToken ct)
    {
        try
        {
            if (row.Version >= 2) await client.SeeNotificationV2Async(row.Id, ct);
            else await client.SeeNotificationAsync(row.Id, ct);
        }
        catch (VrchatApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            // Gone on VRChat's side: nothing left to tell it about.
        }
    }

    /// <summary>Accepts the friend request in a notification.</summary>
    public Task<VrcxProblem?> AcceptAsync(string accountId, string notificationId, CancellationToken ct) =>
        runner.RunAsync(accountId, async client =>
        {
            try
            {
                await client.AcceptFriendRequestNotificationAsync(notificationId, ct);
            }
            catch (VrchatApiException e) when (e.StatusCode == HttpStatusCode.NotFound)
            {
                // Already gone: the row just stops being actionable, as in the original.
            }
            await store.MarkNotificationAsync(db, accountId, notificationId, seen: true, hidden: true, ct);
            await db.SaveChangesAsync(ct);
        }, ct);

    /// <summary>Declines a notification on VRChat. The row stays in the log, marked hidden.</summary>
    public async Task<VrcxProblem?> HideAsync(string accountId, string notificationId, CancellationToken ct)
    {
        var row = await db.Notifications.FirstOrDefaultAsync(n => n.OwnerUserId == accountId && n.Id == notificationId, ct);
        if (row is null) return AccountError.NotificationNotFound;
        return await runner.RunAsync(accountId, async client =>
        {
            if (row.Type == "ignoredFriendRequest" && row.SenderUserId is { } sender) await client.CancelFriendRequestAsync(sender, ct);
            else if (row.Version >= 2) await client.HideNotificationV2Async(notificationId, ct);
            else await client.HideNotificationAsync(notificationId, ct);
            row.Hidden = true;
            await db.SaveChangesAsync(ct);
        }, ct);
    }

    /// <summary>
    /// Answers a notification with one of the responses VRChat offered on it. When VRChat refuses,
    /// the notification is hidden there instead and still counts as answered, as the original does.
    /// Bulk runs request the failure instead so they can stop on an outage or rate limit.
    /// </summary>
    public Task<VrcxProblem?> RespondAsync(string accountId, string notificationId, string responseType, string responseData, bool reportFailure, CancellationToken ct) =>
        runner.RunAsync(accountId, async client =>
        {
            try
            {
                await client.RespondToNotificationV2Async(notificationId, responseType, responseData, ct);
            }
            catch (VrchatApiException e) when (!reportFailure && e is not VrchatUnauthorizedException)
            {
                try
                {
                    await client.HideNotificationV2Async(notificationId, ct);
                }
                catch (VrchatApiException inner) when (inner is not VrchatUnauthorizedException)
                {
                    // It is expired here whatever VRChat says about it now.
                }
            }
            var row = await db.Notifications.FirstOrDefaultAsync(n => n.OwnerUserId == accountId && n.Id == notificationId, ct);
            if (row is not null)
            {
                row.ExpiresAt = time.GetUtcNow();
                row.Seen = true;
                await db.SaveChangesAsync(ct);
            }
        }, ct);

    /// <summary>
    /// As in the original's SendInviteResponseConfirmDialog, a sent response stays sent even
    /// when hiding the invite fails. The caller can retry the hide alone.
    /// </summary>
    public async Task<Result<InviteReply>> SendInviteResponseAsync(string accountId, string notificationId, int responseSlot, Stream? image, CancellationToken ct)
    {
        var problem = await runner.RunAsync(accountId, client => image is null
            ? client.SendInviteResponseAsync(notificationId, responseSlot, ct)
            : client.SendPhotoAsync($"invite/{Uri.EscapeDataString(notificationId)}/response/photo", new Dictionary<string, object> { ["responseSlot"] = responseSlot, ["rsvp"] = true }, image, ct), ct);
        if (problem is not null) return problem;

        try
        {
            var hide = await runner.RunAsync(accountId, client => client.HideNotificationAsync(notificationId, ct), ct);
            if (hide is not null) return new InviteReply(false);
            await store.MarkNotificationAsync(db, accountId, notificationId, seen: null, hidden: true, ct);
            await db.SaveChangesAsync(ct);
            return new InviteReply(true);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Could not hide an invite after sending its reply");
            return new InviteReply(false);
        }
    }

    /// <summary>Takes a notification off the page. The row stays in the database.</summary>
    public async Task<VrcxProblem?> RemoveFromLogAsync(string accountId, string notificationId, CancellationToken ct) =>
        await writer.RemoveFromLogAsync(db, accountId, notificationId, ct) ? null : AccountError.NotificationNotFound;

    /// <summary>
    /// Boops a user. As the original's SendBoopDialog: booping back hides the boops this user sent
    /// that are still open, before sending.
    /// </summary>
    public Task<VrcxProblem?> SendBoopAsync(string accountId, string userId, string? emojiId, CancellationToken ct) =>
        runner.RunAsync(accountId, async client =>
        {
            var now = time.GetUtcNow();
            var link = $"user:{userId}";
            var open = await db.Notifications
                .Where(n => n.OwnerUserId == accountId && n.Type == "boop" && n.Link == link && !n.Hidden && (n.ExpiresAt == null || n.ExpiresAt > now))
                .Select(n => n.Id)
                .ToListAsync(ct);
            foreach (var id in open)
            {
                try { await client.HideNotificationV2Async(id, ct); }
                catch (VrchatApiException ex) when (ex is not VrchatUnauthorizedException) { }
                await store.MarkNotificationAsync(db, accountId, id, seen: null, hidden: true, ct);
            }
            if (open.Count > 0) await db.SaveChangesAsync(ct);
            await client.SendBoopAsync(userId, string.IsNullOrEmpty(emojiId) ? null : emojiId, ct);
        }, ct);

    /// <summary>Accepts a user's friend request. Without a stored notification this sends a request back, as the original does.</summary>
    public Task<VrcxProblem?> AcceptFriendRequestFromAsync(string accountId, string userId, CancellationToken ct) =>
        runner.RunAsync(accountId, async client =>
        {
            var request = await FindFriendRequestAsync(accountId, userId, ct);
            if (request is null)
            {
                await client.SendFriendRequestAsync(userId, ct);
                return;
            }
            await client.AcceptFriendRequestNotificationAsync(request.Id, ct);
            request.Hidden = true;
            await db.SaveChangesAsync(ct);
        }, ct);

    /// <summary>Declines a user's friend request by hiding its notification. Without one, a request this account sent is withdrawn.</summary>
    public Task<VrcxProblem?> DeclineFriendRequestFromAsync(string accountId, string userId, CancellationToken ct) =>
        runner.RunAsync(accountId, async client =>
        {
            var request = await FindFriendRequestAsync(accountId, userId, ct);
            if (request is null)
            {
                await client.CancelFriendRequestAsync(userId, ct);
                return;
            }
            await client.HideNotificationAsync(request.Id, ct);
            request.Hidden = true;
            await db.SaveChangesAsync(ct);
        }, ct);

    private Task<Notification?> FindFriendRequestAsync(string accountId, string userId, CancellationToken ct) =>
        db.Notifications
            .Where(n => n.OwnerUserId == accountId && n.SenderUserId == userId && n.Type == "friendRequest" && !n.Hidden)
            .OrderByDescending(n => n.CreatedAt)
            .FirstOrDefaultAsync(ct);
}
