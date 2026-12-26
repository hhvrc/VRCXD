using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Live;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat.Pipeline;

namespace VRCX.Common.Services.Ingestion;

public interface IPipelineIngestor
{
    /// <summary>
    /// Turns one decoded pipeline event for one account into rows, in its own unit of work, then
    /// publishes what changed. Returns the id of a friend whose presence contradicts itself after
    /// it (the original's "online friend in an offline location" and "offline friend in an
    /// instance"), for the caller to ask VRChat about; null otherwise.
    /// </summary>
    Task<string?> HandleAsync(string accountId, PipelineEvent e, CancellationToken ct);
}

/// <inheritdoc />
public sealed class PipelineIngestor(IDbContextFactory<VrcxContext> dbFactory, VrchatStore store, ILiveEventBus bus, PresenceDebouncer debouncer, FriendWriter friends, ILogger<PipelineIngestor> logger, TimeProvider time, VRCX.Common.Services.Live.DesktopClients desktops, VRCX.Common.Services.Live.InstanceQueues queues, Sessions.CurrentUserCache currentUsers, VRCX.Common.Services.Presence.PresenceLocks presenceLocks, VRCX.Common.Services.Live.DiscordPresenceService? discordPresence = null, VRCX.Common.Features.Notifications.NotificationWriter? notifications = null) : IPipelineIngestor
{
    private readonly TimeProvider _time = time;
    private readonly VRCX.Common.Services.Presence.PresenceLocks _presenceLocks = presenceLocks;

    public async Task<string?> HandleAsync(string accountId, PipelineEvent e, CancellationToken ct)
    {
        // Every account that has this friend gets the same event at the same moment, each on its own
        // pipeline: the friend's presence is read and written by one of them at a time, until the
        // save below has stored it, so the others find it already said (see PresenceLocks).
        using var presenceHeld = e switch
        {
            FriendEvent friendEvent => await _presenceLocks.AcquireAsync([friendEvent.Payload.UserId, friendEvent.Payload.User?.Id], ct),
            CurrentUserEvent => await _presenceLocks.AcquireAsync([accountId], ct),
            _ => null,
        };
        var now = _time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var published = new List<ServerEvent>();
        List<(string State, QueuedInstance Queue)>? announcements = null;

        void QueueChanged(string state, string location, QueuedInstance? queue, bool moved = false)
        {
            if (queue is not null)
                published.Add(LiveEvents.InstanceQueue(accountId, queue, left: state != "queued", removedByMove: moved));
            // After a reconnect VRChat can send a terminal event without a join.
            (announcements ??= []).Add((state, queue ?? new QueuedInstance(location, 0, 0, "", "", now)));
        }
        string? refetch = null;
        // Loud enough to be seen: a shape VRChat changed loses data until the model follows.
        if (e.Malformed is not null)
            logger.LogWarning("Pipeline {Type} for {Account} did not decode as modelled ({Reason}): {Content}", e.Type, accountId, e.Malformed, e.Content);

        switch (e)
        {
            case FriendEvent friend:
                refetch = await HandleFriendAsync(db, accountId, friend, now, published, ct);
                break;

            case CurrentUserEvent self:
                if (self.Type == "user-update" && self.Payload.User is { } me)
                {
                    var meRow = await store.UpsertCurrentUserAsync(db, me, now, ct, whole: false);
                    if (await db.Accounts.FindAsync([accountId], ct) is { } accountRow) await store.RecordAvatarWearAsync(db, accountRow, me.CurrentAvatar, now, ct);
                }
                else if (self.Type == "user-location")
                {
                    var location = VrchatStore.CanonicalLocation(self.Payload.Location);
                    currentUsers.ApplyLocation(accountId, location, self.Payload.TravelingToLocation);
                    var user = await store.EnsureUserAsync(db, accountId, null, now, ct);
                    var kind = location switch
                    {
                        "offline" => PresenceKind.Offline,
                        "traveling" or null or "" => PresenceKind.Location,
                        _ when (await store.GetPresenceAsync(db, user.Id, ct)) is { State: UserState.Offline, PresenceChangedAt: not null } => PresenceKind.Online,
                        _ => PresenceKind.Location,
                    };
                    var presence = await store.ApplyPresenceAsync(db, user, kind, location, self.Payload.TravelingToLocation, null, now, ct);
                    if (presence is not null) published.Add(LiveEvents.Presence(user, presence));
                    await QuestGameLogAsync(db, user, location, now, published, ct);
                    var here = VRCX.Vrchat.VrchatLocation.Parse(location ?? "");
                    foreach (var dropped in queues.RemoveAllBut(accountId, here.IsRealInstance ? here.InstanceLocation : null))
                        QueueChanged("left", dropped.Location, dropped, moved: true);
                }
                break;

            case NotificationEvent n:
                {
                    var row = await store.UpsertNotificationAsync(db, accountId, n.Notification, now, ct);
                    notifications?.Received(db, row);
                    published.Add(LiveEvents.Notification(row, n.Notification.SenderUsername));
                    break;
                }
            case NotificationV2Event n2:
                {
                    var row = await store.UpsertNotificationAsync(db, accountId, n2.Notification, now, ct);
                    notifications?.Received(db, row);
                    published.Add(LiveEvents.Notification(row, n2.Notification.SenderUsername));
                    break;
                }
            case NotificationV2UpdateEvent update:
                {
                    bool? seen = null;
                    if (update.Payload.Updates is { } updates && updates.TryGetProperty("seen", out var seenElement) && seenElement.ValueKind is System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False)
                        seen = seenElement.GetBoolean();
                    await store.MarkNotificationAsync(db, accountId, update.Payload.Id, seen, null, ct);
                    break;
                }
            case NotificationV2DeleteEvent delete:
                foreach (var id in delete.Payload.Ids) await store.MarkNotificationAsync(db, accountId, id, null, true, ct);
                break;
            case NotificationIdEvent byId when byId.NotificationId.Length > 0:
                await store.MarkNotificationAsync(db, accountId, byId.NotificationId,
                    seen: byId.Type is "see-notification" ? true : null,
                    hidden: byId.Type is "hide-notification" or "clear-notification" ? true : null, ct);
                break;
            case NotificationResponseEvent response when response.Payload.NotificationId is { } responded:
                await store.MarkNotificationAsync(db, accountId, responded, true, true, ct);
                break;

            case GroupEvent group:
                await HandleGroupAsync(db, accountId, group, now, ct);
                break;

            case InstanceEvent queue when queue.Type is "instance-queue-joined" or "instance-queue-position" && queue.Payload.InstanceLocation is { Length: > 0 } queueLocation:
                {
                    // The original's instanceQueueUpdate: the place and size, with the names VRCX knows.
                    var (worldName, groupName) = await LocationNamesAsync(db, queueLocation, ct);
                    var queued = new VRCX.Common.Services.Live.QueuedInstance(queueLocation, queue.Payload.Position ?? 0, queue.Payload.QueueSize ?? 0, worldName, groupName, now);
                    queues.Set(accountId, queued);
                    QueueChanged("queued", queueLocation, queued);
                    break;
                }
            case InstanceEvent queueLeft when queueLeft.Type is "instance-queue-left" && queueLeft.Payload.InstanceLocation is { Length: > 0 } leftLocation:
                QueueChanged("left", leftLocation, queues.Remove(accountId, leftLocation));
                break;

            case InstanceEvent instance when instance.Type is "instance-queue-ready" or "instance-closed" && instance.Payload.InstanceLocation is { Length: > 0 } location:
                {
                    if (instance.Type == "instance-queue-ready")
                        QueueChanged("ready", location, queues.Remove(accountId, location));
                    var row = await InstanceNoticeAsync(db, accountId, instance.Type, location, now, ct);
                    db.Notifications.Add(row);
                    notifications?.Received(db, row);
                    published.Add(LiveEvents.Notification(row, null));
                    break;
                }

            case EconomyUpdateEvent economy:
                published.Add(LiveEvents.Credits(accountId, economy.Payload.WalletBalance));
                break;

            case ContentRefreshEvent refresh when !string.IsNullOrEmpty(refresh.Payload.ContentType):
                published.Add(LiveEvents.ContentRefresh(accountId, refresh.Payload.ContentType, refresh.Payload.ActionType ?? ""));
                break;

            case InstanceEvent or ContentRefreshEvent:
                logger.LogDebug("Pipeline {Type} for {Account} (not stored)", e.Type, accountId);
                break;

            default:
                logger.LogDebug("Pipeline {Type} for {Account}: {Content}", e.Type, accountId, e.Content);
                break;
        }

        await db.SaveChangesAsync(ct);
        foreach (var serverEvent in published) bus.Publish(serverEvent);
        if (announcements is not null)
            foreach (var (state, queue) in announcements)
                await desktops.AnnounceQueueAsync(accountId, state, queue, ct);
        // After the save, which is what puts the new place in the presence cache it reads.
        if (e is CurrentUserEvent { Type: "user-location" }) discordPresence?.AccountChanged(accountId);
        return refetch;
    }

    /// <summary>A location that says the friend is not in the game, whatever the event claims.</summary>
    private static bool IsNoPlace(string? location) => location is null or "" or "offline" or "offline:offline";

    /// <summary>
    /// The original's runSetCurrentUserLocationFlow "gameLog support for Quest": with no PC game running,
    /// the account's own location from VRChat is what the game log records. A real instance starts a
    /// stay there (unless one is already open), anything else ends the open one.
    /// </summary>
    private async Task QuestGameLogAsync(VrcxContext db, User me, string? tag, DateTimeOffset now, List<ServerEvent> published, CancellationToken ct)
    {
        if (desktops.IsPlaying(me.Id)) return;
        var clientIds = await db.GameLogClients.AsNoTracking().Where(c => c.AccountId == me.Id).Select(c => c.ClientId).ToListAsync(ct);
        if (clientIds.Any(id => desktops.Get(id)?.GameRunning == true)) return;

        var location = VRCX.Vrchat.VrchatLocation.Parse(tag ?? "");
        var open = await db.InstanceVisits.Where(v => v.UserId == me.Id && v.LeftAt == null && v.Source == VisitSource.GameLog).ToListAsync(ct);
        if (location.IsRealInstance && open.Any(v => v.InstanceLocation == location.InstanceLocation)) return;
        foreach (var visit in open)
        {
            visit.LeftAt = now;
            published.Add(LiveEvents.Visit(me.Id, me.DisplayName, visit.InstanceLocation, VRCX.Vrchat.VrchatLocation.Parse(visit.InstanceLocation).WorldId, joined: false, VisitSource.GameLog, me.Id));
        }
        if (!location.IsRealInstance) return;

        var instance = await store.EnsureInstanceAsync(db, location, now, ct);
        db.InstanceVisits.Add(new InstanceVisit { UserId = me.Id, InstanceLocation = instance.Location, JoinedAt = now, Source = VisitSource.GameLog });
        published.Add(LiveEvents.Visit(me.Id, me.DisplayName, instance.Location, instance.WorldId, joined: true, VisitSource.GameLog, me.Id));
    }

    /// <summary>
    /// The original's instanceQueueReady and instance-closed handler: a notification VRChat never
    /// stores, made locally with the world and group names VRCX knows.
    /// </summary>
    private static async Task<(string WorldName, string GroupName)> LocationNamesAsync(VrcxContext db, string location, CancellationToken ct)
    {
        var parsed = VRCX.Vrchat.VrchatLocation.Parse(location);
        var worldName = parsed.WorldId.Length > 0 ? await db.Worlds.Where(w => w.Id == parsed.WorldId).Select(w => w.Name).FirstOrDefaultAsync(ct) ?? "" : "";
        var groupName = parsed.GroupId is { } groupId ? await db.Groups.Where(g => g.Id == groupId).Select(g => g.Name).FirstOrDefaultAsync(ct) ?? "" : "";
        return (worldName, groupName);
    }

    private static async Task<Notification> InstanceNoticeAsync(VrcxContext db, string accountId, string type, string location, DateTimeOffset now, CancellationToken ct)
    {
        var parsed = VRCX.Vrchat.VrchatLocation.Parse(location);
        var worldName = parsed.WorldId.Length > 0 ? await db.Worlds.Where(w => w.Id == parsed.WorldId).Select(w => w.Name).FirstOrDefaultAsync(ct) ?? "" : "";
        var group = parsed.GroupId is { } groupId ? await db.Groups.Where(g => g.Id == groupId).Select(g => new { g.Name, g.IconUrl }).FirstOrDefaultAsync(ct) : null;
        var groupName = group?.Name ?? "";
        var details = new Dictionary<string, string> { ["location"] = location, ["worldId"] = parsed.WorldId, ["worldName"] = worldName, ["groupName"] = groupName };
        if (parsed.GroupId is { } id) details["groupId"] = id;
        var queueReady = type == "instance-queue-ready";
        return new Notification
        {
            Id = $"vrcx_{(queueReady ? "queueready" : "instanceclosed")}_{Guid.CreateVersion7():N}",
            OwnerUserId = accountId,
            Type = queueReady ? "group.queueReady" : "instance.closed",
            Message = queueReady ? $"Instance ready to join {DisplayLocation(parsed, worldName, groupName)}" : "Instance Closed",
            ImageUrl = queueReady ? group?.IconUrl : null,
            Link = queueReady && parsed.GroupId is { } linkGroup ? $"group:{linkGroup}" : null,
            Details = System.Text.Json.JsonSerializer.SerializeToDocument(details),
            CreatedAt = now,
            FetchedAt = now,
        };
    }

    /// <summary>The original's displayLocation.</summary>
    internal static string DisplayLocation(VRCX.Vrchat.VrchatLocation l, string worldName, string groupName)
    {
        if (l.IsOffline) return "Offline";
        if (l.IsPrivate) return "Private";
        if (l.IsTraveling) return "Traveling";
        if (l.WorldId.Length == 0) return worldName;
        if (groupName.Length > 0) return $"{worldName} {l.OriginalAccessTypeName}({groupName})";
        return l.InstanceId.Length > 0 ? $"{worldName} {l.OriginalAccessTypeName}" : worldName;
    }

    /// <summary>Returns the friend's id when what the event says contradicts itself and VRChat has to be asked.</summary>
    private async Task<string?> HandleFriendAsync(VrcxContext db, string accountId, FriendEvent e, DateTimeOffset now, List<ServerEvent> published, CancellationToken ct)
    {
        var p = e.Payload;
        // The state inside the embedded user is not to be believed (the original overwrites it,
        // "JANK") and is not stored with it: which event it is says the state, written below.
        var user = p.User is not null
            ? await store.UpsertUserAsync(db, p.User, now, ct)
            : await store.EnsureUserAsync(db, p.UserId, null, now, ct);
        string? refetch = null;
        if (p.World is not null) await store.UpsertWorldAsync(db, p.World, now, ct);
        // The original's checkNote. A note not stored yet arrives with the next notes sync.
        if (p.User is not null) await store.ApplySeenNoteAsync(db, accountId, user.Id, p.User.Note, now, ct);

        PresenceEvent? presence = null;
        switch (e.Type)
        {
            case "friend-online":
                {
                    await debouncer.CancelAsync(user.Id, ct);
                    var location = p.Location ?? p.User?.Location;
                    // The original's "online friend in an offline location": believed online, and asked about.
                    if (IsNoPlace(location)) (location, refetch) = (null, user.Id);
                    presence = await store.ApplyPresenceAsync(db, user, PresenceKind.Online, location, p.TravelingToLocation ?? p.User?.TravelingToLocation, p.Platform, now, ct);
                    break;
                }
            case "friend-active":
            case "friend-offline":
                {
                    var kind = e.Type == "friend-active" ? PresenceKind.Active : PresenceKind.Offline;
                    // The original holds an online -> offline/active transition for 170 s and drops it if the
                    // friend comes back in time: VRChat flaps when a client reconnects.
                    var current = await store.GetPresenceAsync(db, user.Id, ct);
                    if (current.State != UserState.Online || current.PresenceChangedAt is null || !await debouncer.ScheduleAsync(user.Id, kind, p.Platform, now, ct))
                        presence = await store.ApplyPresenceAsync(db, user, kind, null, null, p.Platform, now, ct);
                    break;
                }
            case "friend-location":
                {
                    var location = p.Location ?? p.User?.Location;
                    var current = await store.GetPresenceAsync(db, user.Id, ct);
                    if (p.User is null)
                    {
                        // Without the user the original applies the place and no state: a pending offline
                        // keeps waiting, and a friend who is not online is not brought back by it. An
                        // offline friend in an instance is its "fetch user if offline in an instance".
                        if (current.State == UserState.Online && !IsNoPlace(location))
                            presence = await store.ApplyPresenceAsync(db, user, PresenceKind.Location, location, p.TravelingToLocation, p.Platform, now, ct);
                        else if (VRCX.Vrchat.VrchatLocation.Parse(location ?? "").IsRealInstance)
                            refetch = user.Id;
                        break;
                    }
                    // A move to nowhere is not a move: VRChat is asked what they are doing instead.
                    if (IsNoPlace(location))
                    {
                        refetch = user.Id;
                        break;
                    }
                    await debouncer.CancelAsync(user.Id, ct);
                    presence = await store.ApplyPresenceAsync(db, user, PresenceKind.Location, location, p.TravelingToLocation ?? p.User?.TravelingToLocation, p.Platform, now, ct);
                    break;
                }
            case "friend-add":
                {
                    var friendship = await friends.AddAsync(db, accountId, p.UserId, now, ct);
                    if (friendship is not null) published.Add(LiveEvents.Friendship(accountId, p.UserId, user.DisplayName, true, friendship.FriendNumber));
                    break;
                }
            case "friend-delete":
                {
                    var friendship = await friends.RemoveAsync(db, accountId, p.UserId, now, ct);
                    if (friendship is not null) published.Add(LiveEvents.Friendship(accountId, p.UserId, user.DisplayName, false, friendship.FriendNumber));
                    break;
                }
            // friend-update: the user upsert above is the whole job.
        }
        if (presence is not null)
        {
            published.Add(LiveEvents.Presence(user, presence));
            if (presence.InstanceLocation is not null || presence.PreviousLocation is not null)
                published.AddRange(VisitEvents(db, user, presence));
        }
        return refetch;
    }

    private async Task HandleGroupAsync(VrcxContext db, string accountId, GroupEvent e, DateTimeOffset now, CancellationToken ct)
    {
        var p = e.Payload;
        switch (e.Type)
        {
            case "group-joined" when p.GroupId is not null:
                await store.UpsertMembershipAsync(db, p.GroupId, accountId, new VrchatStore.MembershipFields { JoinedAt = now }, now, ct);
                break;
            case "group-left" when p.GroupId is not null:
                {
                    var membership = await db.GroupMembers.FirstOrDefaultAsync(m => m.GroupId == p.GroupId && m.UserId == accountId, ct);
                    membership?.LeftAt = now;
                    break;
                }
            case "group-member-updated" when p.Member is not null:
                await store.UpsertGroupMemberAsync(db, p.Member, now, ct);
                break;
            case "group-role-updated" when p.Role is { GroupId: not null }:
                await store.UpsertGroupRoleAsync(db, p.Role.GroupId, p.Role, now, ct);
                break;
        }
    }

    /// <summary>Visit open/close events for the pipeline-sourced visits this unit of work touched for the user.</summary>
    private static IEnumerable<ServerEvent> VisitEvents(VrcxContext db, User user, PresenceEvent presence)
    {
        if (!db.Presence.TryGetPreviousInstance(user.Id, out var left) || left == presence.InstanceLocation) yield break;
        if (left is not null)
            yield return LiveEvents.Visit(user.Id, user.DisplayName, left, Vrchat.VrchatLocation.Parse(left).WorldId, joined: false, VisitSource.Pipeline);
        if (presence.InstanceLocation is { } entered)
            yield return LiveEvents.Visit(user.Id, user.DisplayName, entered, Vrchat.VrchatLocation.Parse(entered).WorldId, joined: true, VisitSource.Pipeline);
    }
}
