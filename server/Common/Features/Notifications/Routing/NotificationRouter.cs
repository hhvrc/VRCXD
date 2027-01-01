using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Live;
using VRCX.Common.Services;
using VRCX.Common.Services.Images;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Live.Photon;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Vrchat.Models;

namespace VRCX.Common.Features.Notifications.Routing;

/// <summary>Where one notification went, for tests and the Send Test Notification answer.</summary>
public sealed record RoutedNotification(string AccountId, string Kind, IReadOnlyCollection<string> Channels);

/// <summary>
/// The notification router's IO: hears every committed event, has
/// <see cref="NotificationDecider"/> decide for each account it concerns, and delivers. With this
/// on the server the PC's toast, the overlays, the wrist feed and the webhook work with no page
/// open; a page only renders what its own channel is sent.
/// <para>
/// It listens to <see cref="ILiveEventBus"/>, which publishers only write to after their commit,
/// so what an event names can be read back. A friend setting off for another instance is no event
/// (presence waits for the arrival before it records a move), so the commits that change someone's
/// presence also say whose (<see cref="PresenceChanged"/>, from <c>CurrentInstanceWriter</c>, as
/// the status rules hear of them). Nothing is polled: <see cref="RunAsync"/> waits for the next of either. Events are handled a batch at a time (whatever gathered while the last batch
/// was handled), and everything a batch needs is read for the whole batch, so the SQL round trips
/// do not grow with the number of players in a join burst. VRChat is never asked.
/// </para>
/// <para>
/// Delivery: the PC's agent over its /1/ws connection (<c>ShowNotification</c>,
/// <c>UpdateWristFeed</c>), the account's webhook through <see cref="NotificationWebhookQueue"/>,
/// and open pages as a <c>BrowserNotification</c> event (a toast, a line to speak, the alarm).
/// </para>
/// </summary>
public sealed class NotificationRouter : IDisposable
{
    /// <summary>The original's sharedFeed maxEntries.</summary>
    public const int WristMaxRows = 25;

    /// <summary>
    /// The most notifications of one batch and account that get a picture for the PC. A picture is a
    /// download unless it is cached, and a burst of joins is not worth a download each.
    /// </summary>
    public const int MaxImagesPerBatch = 5;

    private static readonly string[] GameLogKinds = ["event", "video", "portal", "avatar", "external"];
    /// <summary>How many rows of one type a pass reads back to find those newer than the last shown.</summary>
    private const int MaxGameLogRowsPerKind = 50;

    /// <summary>How far back from the newest row the first pass of an account looks.</summary>
    private static readonly TimeSpan FirstPassWindow = TimeSpan.FromMinutes(1);

    private static readonly string[] NewestRowKinds = ["event", "video", "portal", "avatar"];

    private readonly IDbContextFactory<VrcxContext> _dbFactory;
    private readonly ILiveEventBus _bus;
    private readonly DesktopClients _desktops;
    private readonly AccountWebhooks _webhooks;
    private readonly NotificationWebhookQueue _webhookQueue;
    private readonly ImageCache _images;
    private readonly IPresenceCache _presence;
    private readonly PhotonService _photon;
    private readonly TimeProvider _time;
    private readonly ILogger<NotificationRouter> _logger;
    private readonly LiveSubscription _events;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, AccountState> _states = new(StringComparer.Ordinal);
    /// <summary>Users whose presence a commit changed, waiting to be looked at. Bounded as the bus is: where nothing reads (a test host), the oldest go.</summary>
    private readonly System.Threading.Channels.Channel<string> _presenceHints = System.Threading.Channels.Channel.CreateBounded<string>(
        new System.Threading.Channels.BoundedChannelOptions(4096) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropOldest });
    /// <summary>Who is on the way and where to, as last seen, so one journey is announced once.</summary>
    private readonly Dictionary<string, string> _travelling = new(StringComparer.Ordinal);

    public NotificationRouter(
        IDbContextFactory<VrcxContext> dbFactory, ILiveEventBus bus, DesktopClients desktops, AccountWebhooks webhooks, NotificationWebhookQueue webhookQueue,
        ImageCache images, IPresenceCache presence, PhotonService photon, TimeProvider time, ILogger<NotificationRouter> logger)
    {
        (_dbFactory, _bus, _desktops, _webhooks, _webhookQueue, _images, _presence, _photon, _time, _logger) = (dbFactory, bus, desktops, webhooks, webhookQueue, images, presence, photon, time, logger);
        // From construction on, which is at startup: an event published before the loop runs waits here.
        // Its own queue that drops nothing: a browser may lose an event, the decider may not.
        _events = bus.SubscribeLossless(IsRelevant);
    }

    /// <summary>Events waiting for the next pass.</summary>
    public int QueuedEvents => _events.Reader.Count;

    public void Dispose() => _events.Dispose();

    private sealed record WristEntry(DateTimeOffset At, string Name, string Text, bool Friend, bool Favorite, string? UserId,
        string Kind, string Status, string PreviousStatus, string ShortName, string ShortText, bool Traveling,
        string Place, string Region, bool Strict, string ReleaseStatus, string PreviousTrustLevel);

    /// <summary>What is remembered of an account between batches. Lost on a restart: the wrist feed then fills again from what happens.</summary>
    private sealed class AccountState
    {
        public DateTimeOffset? EnteredAt;
        public DateTimeOffset? LeavingAt;
        /// <summary>playNoty's notyMap.</summary>
        public readonly Dictionary<string, DateTimeOffset> Played = new(StringComparer.Ordinal);
        /// <summary>playNotyAlarm's lastAlarmAt: when the account's alarm last sounded.</summary>
        public DateTimeOffset? LastAlarmAt;
        public DateTimeOffset? LastWatchAt;
        public readonly List<WristEntry> Rows = [];
        /// <summary>Friends on the way somewhere, pinned above the rows, by user id.</summary>
        public readonly Dictionary<string, WristEntry> Travellers = new(StringComparer.Ordinal);
        public bool WristDirty = true;
        /// <summary>The newest game log row of each type that was looked at, so it is not shown twice.</summary>
        public readonly Dictionary<string, string> LastGameLog = new(StringComparer.Ordinal);
    }

    private sealed record AccountInfo(string Id, NotificationSettings Settings, string[] FavoriteGroups, string DisplayName, string Status, bool FriendsLoaded);

    private sealed record ClientRow(string ClientId, string? AccountId, DateTimeOffset? GameStartedAt, bool GameNoVr);

    private sealed record UserRow(string Id, string DisplayName, string Status, string? StatusDescription, string TrustLevel, string? IconUrl, string? ProfilePicOverride, string? CurrentAvatarThumbnailImageUrl, string? PreviousStatus, string? PreviousTrustLevel);

    /// <summary>Whether an event is the router's business at all. Most are not (now playing positions, content changes) and cost nothing here.</summary>
    private static bool IsRelevant(ServerEvent e) =>
        e.EventCase is ServerEvent.EventOneofCase.Presence or ServerEvent.EventOneofCase.User or ServerEvent.EventOneofCase.Friendship
            or ServerEvent.EventOneofCase.Notification or ServerEvent.EventOneofCase.Photon or ServerEvent.EventOneofCase.Desktop
        || (e.EventCase == ServerEvent.EventOneofCase.Visit && e.Visit is { Source: "game_log", AccountId.Length: > 0 })
        || (e.EventCase == ServerEvent.EventOneofCase.GameLog && e.GameLog.AccountId.Length > 0 && e.GameLog.Kinds.Any(GameLogKinds.Contains));

    /// <summary>A commit changed these users' presence (in Redis by now). Costs nothing here; the next pass reads where they are.</summary>
    public void PresenceChanged(IReadOnlyCollection<string> userIds)
    {
        foreach (var id in userIds) _presenceHints.Writer.TryWrite(id);
    }

    /// <summary>The loop of the hosted service: handles events as they come, until stopped.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (true)
        {
            var next = await Task.WhenAny(_events.Reader.WaitToReadAsync(ct).AsTask(), _presenceHints.Reader.WaitToReadAsync(ct).AsTask()).ConfigureAwait(false);
            if (!await next.ConfigureAwait(false)) return;
            try
            {
                await RunPendingAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Routing notifications failed");
            }
        }
    }

    /// <summary>Handles every event that is waiting, as one batch. Returns what was delivered where.</summary>
    public async Task<IReadOnlyList<RoutedNotification>> RunPendingAsync(CancellationToken ct)
    {
        var events = new List<ServerEvent>();
        while (_events.Reader.TryRead(out var e)) events.Add(e);
        var hinted = new HashSet<string>(StringComparer.Ordinal);
        while (_presenceHints.Reader.TryRead(out var id)) hinted.Add(id);
        if (events.Count == 0 && hinted.Count == 0) return [];
        await _gate.WaitAsync(ct);
        try
        {
            // Keep the drained batch until its reads succeed. Once delivery starts a retry
            // could duplicate a toast or a webhook, so only retry preparation.
            var prepared = false;
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await HandleAsync(events, hinted, null, ct, prepared: () => prepared = true) ?? [];
                }
                catch (Exception ex) when (!prepared && attempt < 4 && !ct.IsCancellationRequested
                    && ex is TimeoutException or System.Data.Common.DbException or StackExchange.Redis.RedisException)
                {
                    _logger.LogWarning(ex, "Notification reads failed on attempt {Attempt}, retrying the batch", attempt);
                    await Task.Delay(TimeSpan.FromMilliseconds(100 * (1 << (attempt - 1))), ct);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public sealed record TestRecipients(string[] Destinations, string Selection);

    private NotificationEvent TestEvent() => new() { Kind = "Event", CreatedAt = _time.GetUtcNow(), Data = "Test notification.", Forced = true };

    // Bind the confirmation to the exact saved addresses, including edits that
    // leave the same masked hint. Only the digest and display labels leave here.
    private static TestRecipients Recipients(IEnumerable<FeedDestination> destinations)
    {
        var selected = destinations.Where(d => d.Accepts("Event")).OrderBy(d => d.Id).ToArray();
        var selection = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(selected.Select(d => new { d.Id, d.Revision, d.Name })));
        return new(selected.Select(d => $"{d.Name} ({d.Hint})").ToArray(), Convert.ToHexString(selection));
    }

    public async Task<Result<TestRecipients>> PreviewTestAsync(string accountId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => new { a.NotificationSettings }).SingleOrDefaultAsync(ct);
        if (account is null) return AccountError.AccountNotFound;
        var settings = NotificationSettingsStore.Normalize(account.NotificationSettings ?? NotificationKinds.Defaults());
        var decision = NotificationDecider.Decide(TestEvent(), settings, new NotificationContext { AccountId = accountId, Now = _time.GetUtcNow() });
        if (!decision.Goes(NotificationChannels.Webhook)) return Recipients([]);
        return Recipients((await _webhooks.CarryingFeedNotificationsAsync([accountId], ct))[accountId]);
    }

    /// <summary>The original's Send Test Notification: one Event notification through the account's channels, past Do Not Disturb.</summary>
    public async Task<Result<RoutedNotification>> TestAsync(string accountId, CancellationToken ct, string? selection = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var test = TestEvent();
            var routed = await HandleAsync([], [], (accountId, test), ct, selection);
            if (routed is null) return AccountError.AccountNotFound;
            return routed.FirstOrDefault() ?? new RoutedNotification(accountId, test.Kind, []);
        }
        finally
        {
            _gate.Release();
        }
    }

    // An event as one account is to hear of it, before the decision. EnteredAt is set for a join:
    // when the account had entered its instance as of that event, so a batch that spans two
    // instances asks each join about its own.
    private sealed record Candidate(string AccountId, NotificationEvent Event, DateTimeOffset? EnteredAt = null);

    private async Task<List<RoutedNotification>?> HandleAsync(List<ServerEvent> events, HashSet<string> hinted, (string AccountId, NotificationEvent Event)? forced, CancellationToken ct, string? selection = null, Action? prepared = null)
    {
        // Who set off for another instance since the last pass: read from where presence is kept.
        var travelling = new List<(string UserId, string Destination, DateTimeOffset At)>();
        var arrived = new List<string>();
        if (hinted.Count > 0)
        {
            var seen = await _presence.GetManyAsync(hinted, ct);
            foreach (var id in hinted)
            {
                if (seen.GetValueOrDefault(id) is { Location: "traveling", TravelingToLocation: { Length: > 0 } destination } presence)
                {
                    if (_travelling.GetValueOrDefault(id) == destination) continue;
                    travelling.Add((id, destination, presence.TravelingSince ?? _time.GetUtcNow()));
                }
                else if (_travelling.ContainsKey(id)) arrived.Add(id);
            }
        }

        // Most events are none of the router's business (now playing positions, content changes):
        // those cost nothing here.
        var relevant = events.Where(IsRelevant).ToList();
        if (relevant.Count == 0 && forced is null && travelling.Count == 0 && arrived.Count == 0) return [];

        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var accounts = (await db.Accounts.AsNoTracking()
                .Select(a => new { a.UserId, a.NotificationSettings, a.Settings, a.User.DisplayName, a.User.Status, a.LastFriendSyncAt })
                .ToListAsync(ct))
            .Select(a => new AccountInfo(a.UserId, NotificationSettingsStore.Normalize(a.NotificationSettings ?? NotificationKinds.Defaults()), a.Settings.FavoriteFriendGroups ?? [], a.DisplayName, a.Status, a.LastFriendSyncAt is not null))
            .ToDictionary(a => a.Id, StringComparer.Ordinal);
        if (forced is { } asked && !accounts.ContainsKey(asked.AccountId)) return null;
        if (accounts.Count == 0) return [];
        await _desktops.RecordActivityAsync(relevant.Where(e =>
            (e.Notification is { } n && accounts.ContainsKey(n.OwnerUserId)) ||
            (e.Friendship is { } f && accounts.ContainsKey(f.OwnerUserId))), ct);
        var accountIds = accounts.Keys.ToArray();
        var now = _time.GetUtcNow();

        // The PCs: which connected agent is whose, and what the game is doing there.
        var connected = _desktops.ConnectedIds;
        var clients = connected.Count == 0 ? [] : await db.GameLogClients.AsNoTracking()
            .Where(c => connected.Contains(c.ClientId)).OrderByDescending(c => c.LastSeenAt).ThenBy(c => c.ClientId)
            .Select(c => new ClientRow(c.ClientId, c.AccountId, c.GameStartedAt, c.GameNoVr)).ToListAsync(ct);
        var clientOwners = clients.Select(c => (c.ClientId, c.AccountId)).ToList();
        (DesktopClient Desktop, ClientRow? Row)? DesktopOf(string accountId)
        {
            var clientId = _desktops.SelectClient(accountId, connected, clientOwners);
            var row = clients.FirstOrDefault(c => c.ClientId == clientId);
            return clientId is not null && _desktops.Get(clientId) is { } desktop ? (desktop, row) : null;
        }

        if (relevant.Any(e => e.EventCase == ServerEvent.EventOneofCase.Desktop))
        {
            foreach (var account in accounts.Values.ToList())
            {
                State(account.Id).WristDirty = true;
                if (await EndDoNotDisturbOnGameStartAsync(db, account, clients, now, ct) is { } ended) accounts[account.Id] = ended;
            }
        }

        // Where each account's game is, and since when (the original's lastLocation).
        var stays = (await db.InstanceVisits.AsNoTracking()
                .Where(v => accountIds.Contains(v.UserId) && v.LeftAt == null && v.Source == VisitSource.GameLog)
                .Select(v => new { v.UserId, v.InstanceLocation, v.JoinedAt }).ToListAsync(ct))
            .GroupBy(v => v.UserId).ToDictionary(g => g.Key, g => g.MaxBy(v => v.JoinedAt)!, StringComparer.Ordinal);

        // The game log rows the batch announced: every Event, Video, Portal and Avatar row stored since the last pass, and every
        // External row that asks for a notification.
        var cursors = new List<(AccountState State, string Type, string Key)>();
        var gameLogRows = new List<(string AccountId, GameLogRowResponse Row)>();
        foreach (var group in relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.GameLog).GroupBy(e => e.GameLog.AccountId))
        {
            if (!accounts.ContainsKey(group.Key)) continue;
            var queries = new GameLogQueries(db, _presence, _desktops);
            foreach (var kind in group.SelectMany(e => e.GameLog.Kinds).Where(NewestRowKinds.Contains).Distinct())
            {
                var type = kind switch { "event" => "Event", "video" => "VideoPlay", "portal" => "PortalSpawn", _ => "AvatarChange" };
                // Every row stored since the last one shown, as the original queues each entry as it
                // comes. With none shown yet (a restart), those within a minute of the newest, not the history.
                var state = State(group.Key);
                var shown = state.LastGameLog.TryGetValue(type, out var lastKey) && long.TryParse(lastKey.AsSpan(lastKey.IndexOf(':') + 1), out var id) ? id : (long?)null;
                var recent = await queries.ListAsync(group.Key, type, null, false, MaxGameLogRowsPerKind, ct);
                var newer = (shown is { } last
                    ? recent.Where(r => r.Id > last)
                    : recent.Where(r => r.CreatedAt >= recent[0].CreatedAt - FirstPassWindow)).ToArray();
                if (newer.Length == 0) continue;
                cursors.Add((state, type, newer.MaxBy(r => r.Id)!.Key));
                gameLogRows.AddRange(newer.OrderBy(r => r.Id).Select(r => (group.Key, r)));
            }
            // As the original's External case, which queues each one that asks to notify as it comes:
            // the newest row may be one that asked for none. One read for all of them.
            var external = group.SelectMany(e => e.GameLog.NotifyingExternalIds).Select(id => $"External:{id}").ToArray();
            if (external.Length == 0) continue;
            gameLogRows.AddRange((await queries.RowsAsync(group.Key, external, ct)).Reverse().Select(row => (group.Key, row)));
        }

        var photon = new List<(string AccountId, NotificationEvent Event)>();
        foreach (var e in relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.Photon && e.Photon.NotysJson.Length > 0 && accounts.ContainsKey(e.Photon.AccountId)))
            photon.AddRange(PhotonNotys(e).Select(n => (e.Photon.AccountId, n)));

        var notificationIds = relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.Notification).Select(e => e.Notification.NotificationId).Distinct().ToArray();
        var notifications = notificationIds.Length == 0 ? [] : (await db.Notifications.AsNoTracking()
                .Where(n => notificationIds.Contains(n.Id))
                .Select(n => new { n.Id, n.OwnerUserId, n.Details, n.ImageUrl, n.CreatedAt }).ToListAsync(ct))
            .ToDictionary(n => (n.OwnerUserId, n.Id));

        var userIds = relevant.SelectMany(e => e.EventCase switch
            {
                ServerEvent.EventOneofCase.Presence => [e.Presence.UserId],
                ServerEvent.EventOneofCase.User => [e.User.UserId],
                ServerEvent.EventOneofCase.Friendship => [e.Friendship.FriendUserId],
                ServerEvent.EventOneofCase.Notification => [e.Notification.SenderUserId],
                ServerEvent.EventOneofCase.Visit => [e.Visit.UserId],
                _ => Array.Empty<string>(),
            })
            .Concat(travelling.Select(t => t.UserId))
            .Concat(gameLogRows.Select(r => r.Row.UserId ?? ""))
            .Concat(photon.Select(p => p.Event.UserId ?? ""))
            .Where(id => id.Length > 0).Distinct().ToArray();

        var friends = new HashSet<(string, string)>();
        var favorites = Enumerable.Empty<FavoriteFriendMembership>().ToLookup(f => (f.OwnerUserId, f.TargetId));
        var moderated = new List<(string Owner, string Target, string Type)>();
        var users = new Dictionary<string, UserRow>(StringComparer.Ordinal);
        var nicknames = new Dictionary<string, string>(StringComparer.Ordinal);
        if (userIds.Length > 0)
        {
            friends = (await db.Friendships.AsNoTracking()
                .Where(f => f.EndedAt == null && accountIds.Contains(f.OwnerUserId) && userIds.Contains(f.FriendUserId))
                .Select(f => new { f.OwnerUserId, f.FriendUserId }).ToListAsync(ct)).Select(f => (f.OwnerUserId, f.FriendUserId)).ToHashSet();
            // The groups themselves, in one read: which of them count is the account's choice, and
            // each channel's that has its own, so more channels ask for no more reads.
            var owners = friends.Select(f => f.Item1).Distinct().ToArray();
            if (owners.Length > 0)
                favorites = (await FavoriteFriends.Memberships(db, owners, userIds).ToListAsync(ct)).ToLookup(f => (f.OwnerUserId, f.TargetId));
            if (relevant.Any(e => e.EventCase == ServerEvent.EventOneofCase.Visit))
                moderated = (await db.PlayerModerations.AsNoTracking()
                    .Where(m => accountIds.Contains(m.OwnerUserId) && userIds.Contains(m.TargetUserId) && (m.Type == PlayerModerationTypes.Block || m.Type == PlayerModerationTypes.Mute))
                    .Select(m => new { m.OwnerUserId, m.TargetUserId, m.Type }).ToListAsync(ct)).Select(m => (m.OwnerUserId, m.TargetUserId, m.Type)).ToList();
            var statusIds = relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.User && e.User.Changed.Contains("status"))
                .Select(e => e.User.UserId).Distinct().ToArray();
            var trustIds = relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.User && e.User.Changed.Contains("trust"))
                .Select(e => e.User.UserId).Distinct().ToArray();
            users = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id))
                .Select(u => new UserRow(u.Id, u.DisplayName, u.Status, u.StatusDescription, u.TrustLevel, u.IconUrl, u.ProfilePicOverride, u.CurrentAvatarThumbnailImageUrl,
                    statusIds.Contains(u.Id) ? db.UserStatusChanges.Where(c => c.UserId == u.Id)
                        .OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id)
                        .Select(c => c.Status == u.Status && c.Status != c.PreviousStatus && (c.StatusDescription ?? "") == (c.PreviousStatusDescription ?? "")
                            && (c.StatusDescription ?? "") == (u.StatusDescription ?? "") ? c.PreviousStatus : null).FirstOrDefault() : null,
                    // The level before, unless the newest change on record is not the one to the level shown.
                    trustIds.Contains(u.Id) ? db.UserTrustChanges.Where(c => c.UserId == u.Id)
                        .OrderByDescending(c => c.ChangedAt).ThenByDescending(c => c.Id)
                        .Select(c => c.TrustLevel == u.TrustLevel ? c.PreviousTrustLevel : null).FirstOrDefault() : null))
                .ToDictionaryAsync(u => u.Id, StringComparer.Ordinal, ct);
            if (accounts.Values.Any(a => a.Settings.NotificationTtsNickName))
                nicknames = (await db.UserMemos.AsNoTracking().Where(m => userIds.Contains(m.UserId)).Select(m => new { m.UserId, m.Memo }).ToListAsync(ct))
                    .Where(m => m.Memo.Length > 0).ToDictionary(m => m.UserId, m => m.Memo.Split('\n')[0], StringComparer.Ordinal);
        }

        bool IsFavorite(string accountId, string? userId, string[] groups) =>
            userId is not null && favorites[(accountId, userId)].Any(f => FavoriteFriends.Counts(f, groups));

        var renamed = relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.User && e.User.Changed.Contains("display_name")).Select(e => e.User.UserId).Distinct().ToArray();
        var previousNames = renamed.Length == 0 ? [] : (await db.UserDisplayNameChanges.AsNoTracking().Where(c => renamed.Contains(c.UserId))
                .Select(c => new { c.UserId, c.ChangedAt, c.PreviousDisplayName, c.DisplayName }).ToListAsync(ct))
            .GroupBy(c => c.UserId).ToDictionary(g => g.Key, g => g.MaxBy(c => c.ChangedAt)!, StringComparer.Ordinal);

        var worldIds = relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.Presence)
            .Select(e => e.Presence.Location)
            .Concat(travelling.Select(t => t.Destination))
            .Concat(relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.Visit).Select(e => e.Visit.InstanceLocation))
            .Select(l => VrchatLocation.Parse(l).WorldId).Where(id => id.StartsWith("wrld_", StringComparison.Ordinal)).Distinct().ToArray();
        var worlds = worldIds.Length == 0 ? [] : await db.Worlds.AsNoTracking().Where(w => worldIds.Contains(w.Id))
            .Select(w => new { w.Id, w.Name }).ToDictionaryAsync(w => w.Id, w => w.Name, StringComparer.Ordinal, ct);
        string? WorldName(string? location) => worlds.GetValueOrDefault(VrchatLocation.Parse(location).WorldId) is { Length: > 0 } name ? name : null;

        // Who the game log has in each account's instance: a friend on the way there is "joining"
        // unless they are in already, and the wrist's bottom bar counts them.
        var here = stays.Values.Select(s => s.InstanceLocation).Distinct().ToArray();
        var needPlayers = here.Length > 0 && (travelling.Count > 0
            || accounts.Keys.Any(id => DesktopOf(id) is { Desktop: var d } && d.Can(Capability.Openvr)));
        var players = !needPlayers ? [] : (await db.InstanceVisits.AsNoTracking()
                .Where(v => here.Contains(v.InstanceLocation) && v.LeftAt == null && v.Source == VisitSource.GameLog)
                .Select(v => new { v.InstanceLocation, v.UserId }).ToListAsync(ct))
            .GroupBy(v => v.InstanceLocation).ToDictionary(g => g.Key, g => g.Select(v => v.UserId).ToHashSet(StringComparer.Ordinal), StringComparer.Ordinal);

        // Finish the shared reads before advancing any game-log or travel cursor.
        var carrying = await _webhooks.CarryingFeedNotificationsAsync(accountIds, ct);
        prepared?.Invoke();
        foreach (var (state, type, key) in cursors) state.LastGameLog[type] = key;
        foreach (var (id, destination, _) in travelling) _travelling[id] = destination;
        foreach (var id in arrived) _travelling.Remove(id);
        foreach (var state in _states.Values)
            foreach (var id in arrived)
                if (state.Travellers.Remove(id)) state.WristDirty = true;

        // The account's own leaves of this batch first: a leave logged with the account's own
        // departure is held back whichever of the two the log lists first.
        var ownLeaves = relevant.Where(e => e.EventCase == ServerEvent.EventOneofCase.Visit && !e.Visit.Joined && e.Visit.UserId == e.Visit.AccountId)
            .Select(e => (e.Visit.AccountId, At: e.At.ToDateTimeOffset())).ToList();

        var candidates = new List<Candidate>();
        foreach (var e in relevant)
        {
            var at = e.At?.ToDateTimeOffset() ?? now;
            switch (e.EventCase)
            {
                case ServerEvent.EventOneofCase.Presence:
                {
                    var p = e.Presence;
                    foreach (var account in accounts.Values.Where(a => friends.Contains((a.Id, p.UserId))))
                    {
                        var state = State(account.Id);
                        // Arrived somewhere, or gone: no longer on the way.
                        _travelling.Remove(p.UserId);
                        if (state.Travellers.Remove(p.UserId)) state.WristDirty = true;
                        // The bottom bar counts the friends online.
                        if (p.Kind is "online" or "offline") state.WristDirty = true;
                        var about = new NotificationEvent { Kind = "", CreatedAt = at, UserId = p.UserId, DisplayName = p.DisplayName };
                        if (p.Kind == "online")
                            candidates.Add(new(account.Id, about with { Kind = "Online", Location = p.Location, WorldName = p.Location.Length > 0 ? WorldName(p.Location) : null }));
                        else if (p.Kind == "offline")
                            candidates.Add(new(account.Id, about with { Kind = "Offline" }));
                        else if (p.Kind == "location" && p.Location.Length > 0 && p.Location != "traveling")
                            candidates.Add(new(account.Id, about with { Kind = "GPS", Location = p.Location, WorldName = WorldName(p.Location) ?? "" }));
                    }
                    break;
                }
                case ServerEvent.EventOneofCase.User:
                {
                    var u = e.User;
                    if (!users.TryGetValue(u.UserId, out var user)) break;
                    foreach (var account in accounts.Values.Where(a => friends.Contains((a.Id, u.UserId))))
                    {
                        var about = new NotificationEvent { Kind = "", CreatedAt = at, UserId = u.UserId, DisplayName = user.DisplayName };
                        if (u.Changed.Contains("display_name") && previousNames.GetValueOrDefault(u.UserId) is { } change && change.PreviousDisplayName != change.DisplayName)
                            candidates.Add(new(account.Id, about with { Kind = "DisplayName", DisplayName = change.DisplayName, PreviousDisplayName = change.PreviousDisplayName }));
                        if (u.Changed.Contains("status"))
                            candidates.Add(new(account.Id, about with { Kind = "Status", Status = user.Status, StatusDescription = user.StatusDescription ?? "", PreviousStatus = user.PreviousStatus }));
                        // A new UserBioChange row: the original's Bio feed entry, which it notifies of since 8be7d6ce.
                        if (u.Changed.Contains("bio"))
                            candidates.Add(new(account.Id, about with { Kind = "Bio" }));
                        if (u.Changed.Contains("trust"))
                            candidates.Add(new(account.Id, about with { Kind = "TrustLevel", TrustLevel = user.TrustLevel, PreviousTrustLevel = user.PreviousTrustLevel }));
                    }
                    break;
                }
                case ServerEvent.EventOneofCase.Friendship:
                {
                    var f = e.Friendship;
                    // The friend list arriving for the first time is not a list of new friends.
                    if (!accounts.ContainsKey(f.OwnerUserId) || f.Initial) break;
                    candidates.Add(new(f.OwnerUserId, new NotificationEvent { Kind = f.IsFriend ? "Friend" : "Unfriend", CreatedAt = at, UserId = f.FriendUserId, DisplayName = f.DisplayName }));
                    break;
                }
                case ServerEvent.EventOneofCase.Notification:
                {
                    var n = e.Notification;
                    if (!accounts.TryGetValue(n.OwnerUserId, out var account)) break;
                    var stored = notifications.GetValueOrDefault((n.OwnerUserId, n.NotificationId));
                    string? Detail(string name) => stored?.Details?.RootElement.StringOrNull(name);
                    candidates.Add(new(account.Id, new NotificationEvent
                    {
                        Kind = n.Type,
                        // VRChat's own time for it, so notifications a sync brings in late are not news.
                        CreatedAt = stored?.CreatedAt ?? at,
                        UserId = n.SenderUserId.Length > 0 ? n.SenderUserId : null,
                        DisplayName = n.SenderDisplayName, SenderUsername = n.SenderDisplayName,
                        Title = n.Title.Length > 0 ? n.Title : null, Message = n.Message,
                        DetailsWorldId = Detail("worldId"), DetailsWorldName = Detail("worldName"),
                        InviteMessage = Detail("inviteMessage"), RequestMessage = Detail("requestMessage"), ResponseMessage = Detail("responseMessage"),
                        ImageUrl = Detail("imageUrl") ?? stored?.ImageUrl,
                    }));
                    break;
                }
                case ServerEvent.EventOneofCase.Visit:
                {
                    var v = e.Visit;
                    if (!accounts.ContainsKey(v.AccountId)) break;
                    var state = State(v.AccountId);
                    state.WristDirty = true;
                    if (v.UserId == v.AccountId)
                    {
                        if (v.Joined)
                        {
                            state.EnteredAt = at;
                            // The original's Location entry: the wrist's Self Location row.
                            candidates.Add(new(v.AccountId, new NotificationEvent { Kind = "Location", CreatedAt = at, Location = v.InstanceLocation, WorldName = WorldName(v.InstanceLocation) ?? "" }));
                        }
                        else state.LeavingAt = at;
                        break;
                    }
                    if (v.Joined && state.Travellers.Remove(v.UserId)) state.WristDirty = true;
                    var kind = v.Joined ? "OnPlayerJoined" : "OnPlayerLeft";
                    var about = new NotificationEvent { Kind = kind, CreatedAt = at, UserId = v.UserId.Length > 0 ? v.UserId : null, DisplayName = v.DisplayName };
                    candidates.Add(new(v.AccountId, about, state.EnteredAt));
                    // The original's moderationAgainstCheck: someone the account blocked or muted came or went.
                    foreach (var (_, _, type) in moderated.Where(m => m.Owner == v.AccountId && m.Target == v.UserId))
                        candidates.Add(new(v.AccountId, about with { Kind = (type == PlayerModerationTypes.Block ? "Blocked" : "Muted") + kind }, state.EnteredAt));
                    break;
                }
            }
        }
        foreach (var (userId, destination, since) in travelling)
        {
            foreach (var account in accounts.Values.Where(a => a.Id != userId && friends.Contains((a.Id, userId))))
            {
                // The original's onPlayerTraveling: a friend on the way to the instance the game is in
                // is "joining"; on the way elsewhere they are only pinned on the wrist.
                var stay = stays.GetValueOrDefault(account.Id);
                var toHere = DesktopOf(account.Id) is { Desktop.GameRunning: true } && stay?.InstanceLocation == VrchatLocation.Parse(destination).InstanceLocation;
                if (toHere && players.GetValueOrDefault(stay!.InstanceLocation)?.Contains(userId) == true) continue;
                candidates.Add(new(account.Id, new NotificationEvent
                {
                    Kind = "OnPlayerJoining", CreatedAt = since, UserId = userId, DisplayName = users.GetValueOrDefault(userId)?.DisplayName ?? "",
                    TravelingElsewhere = !toHere, Location = destination, WorldName = WorldName(destination),
                }));
            }
        }
        // The Photon lobbies' own tables, copied once per account and only for an avatar change.
        var photonAvatars = gameLogRows.Where(r => r.Row.Type == "AvatarChange").Select(r => r.AccountId).Distinct()
            .ToDictionary(id => id, PhotonAvatarChanges, StringComparer.Ordinal);
        foreach (var (accountId, row) in gameLogRows)
        {
            var about = new NotificationEvent { Kind = row.Type, CreatedAt = row.CreatedAt, UserId = row.UserId, DisplayName = row.DisplayName };
            candidates.Add(new(accountId, row.Type switch
            {
                "Event" => about with { Data = row.Data ?? "" },
                "External" => about with { Message = row.Message ?? "" },
                "PortalSpawn" => about with { Location = row.InstanceId, WorldName = row.WorldName },
                "AvatarChange" => about with { Data = row.Data ?? "", ReleaseStatus = ReleaseStatusOf(photonAvatars[accountId], row) },
                _ => about with { VideoName = row.VideoName },
            }));
        }
        candidates.AddRange(photon.Select(p => new Candidate(p.AccountId, p.Event)));
        if (forced is { } test) candidates.Add(new(test.AccountId, test.Event));

        var routed = new List<RoutedNotification>();
        var toWebhook = new Dictionary<FeedDestination, List<QueuedWebhookNotification>>();
        Dictionary<string, DesktopAlarm>? sounds = null;
        var pictured = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var candidate in candidates)
        {
            var account = accounts[candidate.AccountId];
            var e = candidate.Event;
            var state = State(account.Id);
            var found = DesktopOf(account.Id);
            // A second game may opt into desktop toasts, never the primary account's
            // headset, audio, wrist feed or other PC-wide actions.
            var secondary = found?.Row?.AccountId != account.Id
                ? clients.FirstOrDefault(c => _desktops.AcceptsSecondaryToasts(c.ClientId, account.Id)) : null;
            var desktop = secondary is null ? found?.Desktop : _desktops.Get(secondary.ClientId);
            // The original forgets a once-only entry after a minute.
            foreach (var key in state.Played.Where(p => p.Value < now - NotificationDecider.Freshness).Select(p => p.Key).ToList()) state.Played.Remove(key);
            var leaving = ownLeaves.Where(l => l.AccountId == account.Id && l.At <= e.CreatedAt).Select(l => (DateTimeOffset?)l.At).DefaultIfEmpty(state.LeavingAt).Max();
            var context = new NotificationContext
            {
                Now = now,
                AccountId = account.Id,
                AccountDisplayName = account.DisplayName,
                AccountStatus = account.Status,
                FriendsLoaded = account.FriendsLoaded,
                IsFriend = e.UserId is not null && friends.Contains((account.Id, e.UserId)),
                IsFavorite = IsFavorite(account.Id, e.UserId, account.FavoriteGroups),
                ChannelFavorites = account.Settings.FavoriteGroups.Count == 0 ? null
                    : account.Settings.FavoriteGroups.ToDictionary(own => own.Key, own => IsFavorite(account.Id, e.UserId, own.Value), StringComparer.Ordinal),
                EnteredAt = candidate.EnteredAt ?? state.EnteredAt ?? stays.GetValueOrDefault(account.Id)?.JoinedAt,
                LeavingAt = leaving,
                GameRunning = desktop?.GameRunning ?? false,
                SteamVrRunning = secondary is null && desktop?.SteamVrRunning == true,
                GameNoVr = secondary is not null || found?.Row?.GameNoVr == true,
                HmdAfk = desktop?.HmdAfk ?? false,
                LastPlayedAt = NotificationDecider.DedupeKey(e) is { } dedupe && state.Played.TryGetValue(dedupe, out var last) ? last : null,
                LastAlarmAt = state.LastAlarmAt,
                LastWatchAt = state.LastWatchAt,
                Nickname = account.Settings.NotificationTtsNickName && e.UserId is not null ? nicknames.GetValueOrDefault(e.UserId) : null,
            };
            var decision = NotificationDecider.Decide(e, account.Settings, context);
            if (decision.Played is { } played) state.Played[played] = e.CreatedAt;
            if (decision.Message is not { } message) continue;

            var delivered = new List<string>();
            if (decision.Goes(NotificationChannels.Wrist))
            {
                var labels = NotificationDecider.WristLabels(e, message);
                var place = NotificationDecider.WristPlace(e);
                var entry = new WristEntry(e.CreatedAt, message.Title, message.Body, context.IsFriend, context.IsFavoriteOn(NotificationChannels.Wrist), e.UserId,
                    e.TravelingElsewhere ? "GPS" : e.Kind, e.Status ?? "", e.PreviousStatus ?? "", labels.Name, labels.Text, e.TravelingElsewhere,
                    place.Label, place.Region, place.Strict, e.ReleaseStatus ?? "", e.PreviousTrustLevel ?? "");
                // A travelling friend is pinned above the feed until they arrive; everything else is a row.
                if (e.Kind == "OnPlayerJoining" && e.UserId is not null) state.Travellers[e.UserId] = entry;
                else
                {
                    state.Rows.Insert(0, entry);
                    if (state.Rows.Count > WristMaxRows) state.Rows.RemoveRange(WristMaxRows, state.Rows.Count - WristMaxRows);
                }
                state.WristDirty = true;
                delivered.Add(NotificationChannels.Wrist);
            }

            var who = e.UserId is null ? null : users.GetValueOrDefault(e.UserId);
            var imageUrl = account.Settings.ImageNotifications ? ImageUrl(e, who?.IconUrl, who?.ProfilePicOverride, who?.CurrentAvatarThumbnailImageUrl) : "";

            var speak = decision.Goes(NotificationChannels.Tts);
            var alarm = decision.Goes(NotificationChannels.Alarm);
            if (alarm) state.LastAlarmAt = now;
            if (desktop is not null && desktop.Can(Capability.Notifications))
            {
                // Never speak on an unassigned PC. A listening browser keeps its chosen voice and alarm file.
                var pcAudio = found?.Row?.AccountId == account.Id && !_desktops.BrowserPlaysAudio(account.Id);
                var onWindows = desktop.Os != "linux";
                var show = new ShowNotification
                {
                    Title = message.Title, Body = message.Body, OverlayText = message.Text, ImageUrl = imageUrl,
                    Desktop = decision.Goes(NotificationChannels.Desktop),
                    Speech = (pcAudio || (decision.DesktopWatch && found?.Row?.AccountId == account.Id && secondary is null))
                        && speak && desktop.Can(Capability.Speech) ? message.Speech : "",
                    Chime = pcAudio && alarm && desktop.Can(Capability.Chime),
                    Voice = account.Settings.DesktopVoice,
                    RepeatAlarm = pcAudio && alarm && account.Settings.NotificationAlarmRepeat,
                    AlarmVolume = Unsigned.Of(account.Settings.NotificationAlarmVolume),
                    // The XSOverlay switch is "WayVR Notifications" on Linux, as the original's VrTab
                    // labels it, and the agent sends the same message there. OVR Toolkit is a Windows program.
                    Xsoverlay = secondary is null && decision.Goes(NotificationChannels.XsOverlay),
                    OvrtoolkitHud = secondary is null && decision.Goes(NotificationChannels.OvrToolkit) && account.Settings.OvrtHudNotifications && onWindows,
                    OvrtoolkitWrist = secondary is null && decision.Goes(NotificationChannels.OvrToolkit) && account.Settings.OvrtWristNotifications && onWindows,
                    SteamvrOverlay = secondary is null && decision.Goes(NotificationChannels.Overlay) && desktop.Can(Capability.Openvr),
                    // Seconds and 0 to 1, as the original's displayXSNotification passes them.
                    Timeout = Unsigned.Of(account.Settings.NotificationTimeout / 1000),
                    Opacity = account.Settings.NotificationOpacity / 100.0,
                    Position = account.Settings.NotificationPosition,
                    Dark = account.Settings.OverlayDark,
                };
                if (show.Chime && account.Settings.HasDesktopAlarm)
                {
                    // Only load audio for an actual desktop alarm, at most once per batch.
                    if (sounds is null)
                    {
                        var owners = candidates.Select(c => c.AccountId).Distinct().Where(id => accounts[id].Settings.HasDesktopAlarm).ToArray();
                        try
                        {
                            sounds = await db.DesktopAlarms.AsNoTracking().Where(s => owners.Contains(s.AccountId)).ToDictionaryAsync(s => s.AccountId, ct);
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex, "Could not load alarm sounds for this batch");
                            sounds = [];
                        }
                    }
                    if (sounds.TryGetValue(account.Id, out var sound) && sound.Name == account.Settings.NotificationAlarmSound)
                        show.AlarmPcm = Google.Protobuf.ByteString.CopyFrom(sound.Pcm);
                }
                var visual = show.Desktop || show.Xsoverlay || show.OvrtoolkitHud || show.OvrtoolkitWrist || show.SteamvrOverlay;
                if (visual || show.Speech.Length > 0 || show.Chime)
                {
                    // notySaveImage: a picture that cannot be had leaves the notification without one.
                    if (visual && imageUrl.Length > 0 && pictured.GetValueOrDefault(account.Id) < MaxImagesPerBatch)
                    {
                        pictured[account.Id] = pictured.GetValueOrDefault(account.Id) + 1;
                        try
                        {
                            if (await _images.GetAsync(imageUrl, ct) is { } image)
                                show.Image = Google.Protobuf.ByteString.CopyFrom(await File.ReadAllBytesAsync(image.Path, ct));
                        }
                        catch (Exception ex) when (!ct.IsCancellationRequested)
                        {
                            _logger.LogWarning(ex, "Sending a notification without its unavailable image");
                        }
                    }
                    if (await _desktops.PostAsync(desktop.ClientId, new ClientAction { ShowNotification = show }, ct))
                    {
                        if (show.Speech.Length > 0)
                        {
                            if (decision.DesktopWatch) state.LastWatchAt = now;
                            delivered.Add(NotificationChannels.Tts);
                            speak = false;
                        }
                        if (show.Chime) { delivered.Add(NotificationChannels.Alarm); alarm = false; }
                        if (show.Desktop) delivered.Add(NotificationChannels.Desktop);
                        if (show.Xsoverlay) delivered.Add(NotificationChannels.XsOverlay);
                        if (show.OvrtoolkitHud || show.OvrtoolkitWrist) delivered.Add(NotificationChannels.OvrToolkit);
                        if (show.SteamvrOverlay) delivered.Add(NotificationChannels.Overlay);
                    }
                }
            }

            var toast = decision.Goes(NotificationChannels.Browser);
            // A personal PC watch must never fall through to a browser on another device.
            if (decision.WatchOnlySpeech) speak = false;
            if (toast || speak || alarm)
            {
                _bus.Publish(new ServerEvent
                {
                    BrowserNotification = new BrowserNotification
                    {
                        AccountId = account.Id, Kind = e.Kind, Title = message.Title, Body = message.Body, ImageUrl = imageUrl, Toast = toast, Speech = speak ? message.Speech : "",
                        // The page plays the alarm as loud as the account set it, with the sound it
                        // keeps under that name or else the default chime.
                        Chime = alarm,
                        AlarmVolume = alarm ? Unsigned.Of(account.Settings.NotificationAlarmVolume) : 0,
                        AlarmSound = alarm ? account.Settings.NotificationAlarmSound : "",
                        AlarmRepeat = alarm && account.Settings.NotificationAlarmRepeat,
                    },
                });
                if (toast) delivered.Add(NotificationChannels.Browser);
                if (speak) delivered.Add(NotificationChannels.Tts);
                if (alarm) delivered.Add(NotificationChannels.Alarm);
            }

            if (decision.Goes(NotificationChannels.Webhook) && carrying is not null &&
                (!e.Forced || selection is null || selection == Recipients(carrying[account.Id]).Selection))
            {
                var selected = false;
                foreach (var destination in carrying[account.Id])
                {
                    if (!destination.Accepts(e.Kind)) continue;
                    if (!toWebhook.TryGetValue(destination, out var queued)) toWebhook[destination] = queued = [];
                    queued.Add(new QueuedWebhookNotification(e.Kind, message.Title, message.Body, message.Text, e.CreatedAt));
                    selected = true;
                }
                if (selected) delivered.Add(NotificationChannels.Webhook);
            }

            if (delivered.Count > 0) routed.Add(new RoutedNotification(account.Id, e.Kind, delivered));
        }

        foreach (var (destination, queued) in toWebhook)
        {
            var account = accounts[destination.AccountId];
            _webhookQueue.Enqueue(destination with { AccountFilters = FeedDestination.Filters(account.Settings) }, account.DisplayName, queued);
        }

        foreach (var account in accounts.Values)
        {
            var state = State(account.Id);
            if (!state.WristDirty || DesktopOf(account.Id) is not { Desktop: var desktop, Row: var row } || !desktop.Can(Capability.Openvr)) continue;
            var stay = stays.GetValueOrDefault(account.Id);
            var feed = await WristFeedAsync(db, account, state, desktop, row, stay?.InstanceLocation, stay?.JoinedAt, stay is null ? null : players.GetValueOrDefault(stay.InstanceLocation), ct);
            if (await _desktops.PostAsync(desktop.ClientId, new ClientAction { UpdateWristFeed = feed }, ct)) state.WristDirty = false;
        }
        return routed;
    }

    private AccountState State(string accountId)
    {
        if (!_states.TryGetValue(accountId, out var state)) _states[accountId] = state = new AccountState();
        return state;
    }

    /// <summary>
    /// The original's notyGetImage: the notification's own picture, else the user's icon, profile
    /// picture or avatar thumbnail as the server has them stored; a group gets none. Empty for none.
    /// </summary>
    public static string ImageUrl(NotificationEvent e, string? iconUrl, string? profilePicOverride, string? avatarThumbnailUrl)
    {
        if (!string.IsNullOrEmpty(e.ImageUrl)) return e.ImageUrl;
        if (string.IsNullOrEmpty(e.UserId) || e.UserId.StartsWith("grp_", StringComparison.Ordinal)) return "";
        return new[] { iconUrl, profilePicOverride, avatarThumbnailUrl }.FirstOrDefault(url => !string.IsNullOrEmpty(url)) ?? "";
    }

    /// <summary>The avatar changes the account's Photon lobby still holds, the instance before this one's included.</summary>
    private List<PhotonFeedEntry> PhotonAvatarChanges(string accountId)
    {
        var lobby = _photon.Snapshot(accountId);
        return [.. lobby.Events.Concat(lobby.PreviousEvents).Where(e => e is { Type: "ChangeAvatar", Avatar: not null })];
    }

    /// <summary>
    /// Whether the avatar of a stored change is public or private. The row keeps only its name, which
    /// is no key to an avatar, so this is known only for the change the Photon stream itself told of.
    /// Its time is compared to the millisecond: Postgres keeps fewer digits than the stream sends.
    /// </summary>
    private static string? ReleaseStatusOf(List<PhotonFeedEntry> changes, GameLogRowResponse row) =>
        changes.FirstOrDefault(c => c.UserId == row.UserId && c.Avatar!.Name == row.Data && (c.CreatedAt - row.CreatedAt).Duration() < TimeSpan.FromMilliseconds(1))
            ?.Avatar!.ReleaseStatus is ("public" or "private") and var status ? status : null;

    /// <summary>What the original notified about from the Photon stream without storing it (PhotonUpdated.notys_json).</summary>
    private static IEnumerable<NotificationEvent> PhotonNotys(ServerEvent e)
    {
        JsonElement[] notys;
        try
        {
            notys = JsonSerializer.Deserialize<JsonElement[]>(e.Photon.NotysJson) ?? [];
        }
        catch (JsonException)
        {
            yield break;
        }
        foreach (var noty in notys)
        {
            string? Text(string name) => noty.StringOrNull(name);
            if (Text("type") is not { Length: > 0 } kind) continue;
            var at = Text("created_at") is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed) ? parsed : e.At.ToDateTimeOffset();
            yield return new NotificationEvent { Kind = kind, CreatedAt = at, UserId = Text("userId") is { Length: > 0 } id ? id : null, DisplayName = Text("displayName"), Text = Text("text") };
        }
    }

    /// <summary>
    /// Do Not Disturb with "end when the game starts": off once a PC of the account runs a game
    /// session other than the one (if any) it was turned on in. Compared by the session's start as
    /// stored, so an agent that only reconnects while the game keeps running ends nothing.
    /// </summary>
    private async Task<AccountInfo?> EndDoNotDisturbOnGameStartAsync(VrcxContext db, AccountInfo account, List<ClientRow> clients, DateTimeOffset now, CancellationToken ct)
    {
        var dnd = account.Settings.Dnd;
        if (!dnd.EndOnGameStart || !NotificationDecider.Explicit(dnd, now)) return null;
        if (!clients.Any(c => c.AccountId == account.Id && c.GameStartedAt is { } started && started != dnd.GameStartedAt)) return null;
        var row = await db.Accounts.FirstOrDefaultAsync(a => a.UserId == account.Id, ct);
        if (row?.NotificationSettings is not { } stored) return null;
        row.NotificationSettings = stored with { Dnd = stored.Dnd with { Indefinite = false, Until = null, GameStartedAt = null } };
        await db.SaveChangesAsync(ct);
        _logger.LogInformation("Do Not Disturb of {Account} ended: the game started", account.Id);
        return account with { Settings = NotificationSettingsStore.Normalize(row.NotificationSettings) };
    }

    /// <summary>
    /// The wrist overlay's feed (the original's wristFeedUpdate and the bottom bar of Vr.vue): the
    /// travellers, then the rows, with the times in the PC's own zone, and the bottom bar's numbers.
    /// The labels are the original's English ones: the server has no page language.
    /// </summary>
    private async Task<WristFeed> WristFeedAsync(
        VrcxContext db, AccountInfo account, AccountState state, DesktopClient desktop, ClientRow? client, string? location, DateTimeOffset? joinedAt,
        HashSet<string>? players, CancellationToken ct)
    {
        var settings = account.Settings.Wrist;
        var shown = state.Travellers.Values.Reverse().Concat(state.Rows).Take(WristMaxRows).ToList();
        // Read now, so a tag set since a row was added colours it (the original's addTag).
        var tagged = shown.Select(r => r.UserId).OfType<string>().Distinct().ToArray();
        var tagColours = tagged.Length == 0 ? [] : await db.CustomUserTags.AsNoTracking()
            .Where(t => t.OwnerUserId == account.Id && tagged.Contains(t.UserId) && t.Colour != null)
            .ToDictionaryAsync(t => t.UserId, t => t.Colour!, StringComparer.Ordinal, ct);
        var friendIds = await db.Friendships.AsNoTracking().Where(f => f.OwnerUserId == account.Id && f.EndedAt == null).Select(f => f.FriendUserId).Distinct().ToListAsync(ct);
        var online = friendIds.Count == 0 ? 0 : (await _presence.GetManyAsync(friendIds, ct)).Values.Count(p => p.State == UserState.Online);
        var others = players?.Where(id => id != account.Id).ToList() ?? [];
        var friendsHere = others.Count(friendIds.Contains);
        var feed = new WristFeed
        {
            Background = settings.Background,
            HideDevices = settings.HideDevices,
            // The player count with the friends among them in brackets.
            Status = location is null || others.Count == 0 ? "" : friendsHere > 0 ? $"{others.Count} ({friendsHere})" : $"{others.Count}",
            LocationSinceMs = location is not null && joinedAt is { } since ? Unsigned.Of(since.ToUnixTimeMilliseconds()) : 0,
            OnlineSinceMs = !settings.HideUptime && client?.GameStartedAt is { } started ? Unsigned.Of(started.ToUnixTimeMilliseconds()) : 0,
            PcUptime = settings.PcUptime,
            CpuUsage = settings.CpuUsage,
            Minimal = settings.Minimal,
            OnlineFriends = Unsigned.Of(online),
            TimerLabel = "Timer:", PlayersLabel = "Players:", CpuLabel = "CPU:", OnlineLabel = "Online:",
            Hour12 = settings.Hour12,
        };
        var offset = TimeSpan.FromMinutes(desktop.UtcOffsetMinutes);
        feed.Rows.AddRange(shown.Select(r => new WristRow
        {
            Time = r.At.ToOffset(offset).ToString(settings.Hour12 ? "hh:mm tt" : "HH:mm", CultureInfo.InvariantCulture),
            Name = r.Name, Text = r.Text, Friend = r.Friend, Favorite = r.Favorite,
            Kind = r.Kind, Status = r.Status, PreviousStatus = r.PreviousStatus,
            ShortName = r.ShortName, ShortText = r.ShortText, Traveling = r.Traveling,
            Location = r.Place, Region = r.Region, Strict = r.Strict, ReleaseStatus = r.ReleaseStatus, PreviousTrustLevel = r.PreviousTrustLevel,
            Colour = r.UserId is not null ? tagColours.GetValueOrDefault(r.UserId, "") : "",
        }));
        return feed;
    }
}
