using System.Collections.Concurrent;
using System.Text.Json;
using StackExchange.Redis;
using VRCX.Common.Live;

namespace VRCX.Common.Services.Live;

/// <summary>A connected PC: what its agent does (<see cref="Capabilities"/>, named as in the proto without the
/// prefix, lowercase), its OS and folders, whether VRChat and SteamVR run on it, and what its VRChat was
/// last started with (<see cref="LaunchArguments"/>, the original's GetVRChatLaunchArguments; empty when not known).</summary>
public sealed record DesktopClient(
    string ClientId,
    string? ClientName,
    bool GameRunning,
    bool SteamVrRunning = false,
    IReadOnlyList<string>? Capabilities = null,
    string? Os = null,
    AgentFolders? Folders = null,
    int UtcOffsetMinutes = 0,
    bool HmdAfk = false,
    string LaunchArguments = "",
    bool GameLogDisabled = false)
{
    public bool Can(Capability capability) => (Capabilities ?? []).Contains(CapabilityName(capability));

    public static string CapabilityName(Capability capability) =>
        string.Concat(capability.ToString().Select((c, i) => char.IsUpper(c) ? (i > 0 ? "_" : "") + char.ToLowerInvariant(c) : c.ToString()));
}

/// <summary>
/// Where one VRChat client running on a PC is, by its own log: its account, its instance, and the other players its log has there.
/// <paramref name="LogOff"/>: the account turned its game log off, so for it the game counts as not running.
/// </summary>
public sealed record PlayedInstance(string? AccountId, string? Location, IReadOnlySet<string> Present, bool LogOff = false);

/// <summary>The only game on a PC. <paramref name="Run"/> is new for every connection and every start of the game.</summary>
public sealed record SoleGame(Guid Run, string AccountId, string Location);

/// <summary>
/// The desktop apps holding a live socket, and the way to ask one to do something on its PC.
/// Only the latest connection of a client id counts, so a reconnect replaces the old socket.
/// </summary>
public sealed class DesktopClients(ILiveEventBus bus, IConnectionMultiplexer? redis = null)
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private sealed class Connection(ClientHello hello, Func<ClientAction, CancellationToken, Task> send)
    {
        public string? Name { get; } = hello.ClientName;
        public bool SecondaryGameToasts { get; } = hello.SecondaryGameToasts;
        public IReadOnlyList<string> Capabilities { get; } =
            hello.Capabilities.Where(c => c != Capability.Unspecified).Select(DesktopClient.CapabilityName).Distinct().ToList();
        public string? Os { get; } = string.IsNullOrEmpty(hello.Os) ? null : hello.Os;
        public AgentFolders? Folders { get; } = hello.Folders;
        public int UtcOffsetMinutes { get; } = hello.UtcOffsetMinutes;
        public Func<ClientAction, CancellationToken, Task> Send { get; } = send;
        public string? AccountId { get; set; }
        public bool OwnerChanged { get; set; }
        public bool AudioInBrowser { get; set; }
        public bool TrayDot { get; set; }
        public bool? IpcListening { get; set; }
        public IReadOnlyList<string> ReportedCapabilities => IpcListening is { } listening
            ? [.. Capabilities, listening ? "ipc_listening" : "ipc_waiting"] : Capabilities;
        /// <summary>See <see cref="SoleGame"/>.</summary>
        public Guid Run { get; private set; } = Guid.NewGuid();
        public bool GameRunning
        {
            get;
            set
            {
                if (field != value) Run = Guid.NewGuid();
                field = value;
            }
        }
        public bool SteamVrRunning { get; set; }
        public bool HmdAfk { get; set; }
        public string LaunchArguments { get; set; } = "";
        public IReadOnlyList<PlayedInstance> Playing { get; set; } = [];
        /// <summary>The account turned its game log off: the game counts as not running here, as the original's runUpdateIsGameRunningFlow does.</summary>
        public bool GameLogDisabled { get; set; }
        public bool EffectiveGameRunning => GameRunning && !GameLogDisabled;
    }

    private sealed record Pending(string ClientId, TaskCompletionSource<ActionResult?> Answer);

    private readonly ConcurrentDictionary<string, Connection> _connections = new();
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    private readonly ConcurrentDictionary<object, BrowserDelivery> _pages = new();
    private readonly SemaphoreSlim _trayLock = new(1, 1);

    public bool BrowserPlaysAudio(string accountId) => _pages.Any(p => p.Value.AccountId == accountId && p.Value.Audio);

    public async Task SetPageAsync(object socket, BrowserDelivery? page, CancellationToken ct)
    {
        if (page is { } message && (message.AccountId.Length > 128 || message.NotificationFilters.Count > 256 ||
            message.NotificationFilters.Any(f => f.Length > 128))) return;
        if (page is null || page.AccountId.Length == 0)
        {
            if (!_pages.TryRemove(socket, out _)) return;
        }
        else _pages[socket] = page;
        await RefreshTrayAsync(ct, page);
    }

    public async Task SetOwnerAsync(string clientId, object connection, string? accountId, CancellationToken ct)
    {
        if (!_connections.TryGetValue(clientId, out var current) || !ReferenceEquals(current, connection) || current.AccountId == accountId) return;
        current.OwnerChanged = current.AccountId is not null;
        current.AccountId = accountId;
        StatusChanged?.Invoke(null);
        await RefreshTrayAsync(ct);
    }

    private sealed record Badge(bool Enabled, string[] Filters, bool Notifications, bool Friends);
    private readonly Dictionary<string, Badge> _badges = new();

    // Match notificationLightsNav, including the original's exceptions for v1.
    private static bool Lights(NotificationReceived n, Badge badge) =>
        (badge.Filters.Length == 0 || badge.Filters.Contains(n.Type)) &&
        (n.Version == 2 || (n.SenderUserId != n.OwnerUserId && n.Type is not ("friendRequest" or "ignoredFriendRequest") && !n.Type.Contains('.')));

    public Task RecordActivityAsync(IEnumerable<ServerEvent> events, CancellationToken ct)
    {
        var activity = events.Where(e => e.Notification is not null || e.Friendship is not null)
            .ToLookup(e => e.Notification?.OwnerUserId ?? e.Friendship.OwnerUserId);
        return activity.Count == 0 ? Task.CompletedTask : RefreshTrayAsync(ct, activity: activity);
    }

    private async Task RefreshTrayAsync(CancellationToken ct, BrowserDelivery? page = null, ILookup<string, ServerEvent>? activity = null)
    {
        await _trayLock.WaitAsync(ct);
        try
        {
            var owners = _connections.Values.Select(p => p.AccountId).OfType<string>()
                .Concat(activity?.Select(g => g.Key) ?? []).Distinct().ToList();
            if (page is { HasTrayEnabled: true, AccountId.Length: > 0 } && !owners.Contains(page.AccountId)) owners.Add(page.AccountId);
            var missing = owners.Where(id => !_badges.ContainsKey(id)).ToArray();
            var loaded = await Task.WhenAll(missing.Select(async id =>
            {
                Badge? saved = null;
                try
                {
                    if (redis is not null && await redis.GetDatabase().StringGetAsync("tray:" + id) is { IsNull: false } json)
                        saved = JsonSerializer.Deserialize<Badge>(json.ToString());
                }
                catch (Exception ex) when (ex is RedisException or JsonException) { /* Keep delivery working during cache outages. */ }
                return saved ?? new Badge(true, [], false, false);
            }));
            for (var i = 0; i < missing.Length; i++) _badges[missing[i]] = loaded[i];
            var writes = new List<Task>();
            foreach (var id in owners)
            {
                var before = _badges[id];
                var badge = before;
                if (page is { HasTrayEnabled: true } && page.AccountId == id)
                    badge = badge with
                    {
                        Enabled = page.TrayEnabled,
                        Filters = before.Filters.SequenceEqual(page.NotificationFilters) ? before.Filters : [.. page.NotificationFilters],
                        Notifications = before.Notifications && !page.MarkAllRead && !page.NotificationsOpen,
                        Friends = before.Friends && !page.MarkAllRead && !page.FriendsOpen,
                    };
                if (activity is not null && activity.Contains(id))
                {
                    var pages = _pages.Values.Where(p => p.AccountId == id).ToArray();
                    badge = badge with
                    {
                        Notifications = badge.Notifications || (!pages.Any(p => p.NotificationsOpen) && activity[id].Any(e => e.Notification is { } n && Lights(n, badge))),
                        Friends = badge.Friends || (!pages.Any(p => p.FriendsOpen) && activity[id].Any(e => e.Friendship is not null)),
                    };
                }
                if (badge == before) continue;
                _badges[id] = badge;
                if (redis is not null) writes.Add(redis.GetDatabase().StringSetAsync("tray:" + id, JsonSerializer.Serialize(badge)));
            }
            try { await Task.WhenAll(writes); }
            catch (Exception redisError) when (redisError is RedisException or TimeoutException) { /* The in-memory badge still reaches the PC. */ }
            foreach (var (_, pc) in _connections)
            {
                var audio = pc.AccountId is { } account && BrowserPlaysAudio(account);
                if ((pc.OwnerChanged || (audio && !pc.AudioInBrowser)) && pc.Capabilities.Contains("chime"))
                {
                    using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    stop.CancelAfter(TimeSpan.FromSeconds(2));
                    try { await pc.Send(new ClientAction { StopAlarm = true }, stop.Token); }
                    catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or ObjectDisposedException or OperationCanceledException) { }
                }
                pc.OwnerChanged = false;
                pc.AudioInBrowser = audio;
                if (!pc.Capabilities.Contains("tray")) continue;
                var dot = pc.AccountId is { } owner && _badges.TryGetValue(owner, out var current) && current.Enabled &&
                    (current.Notifications || current.Friends || _pages.Values.Any(p => p.AccountId == owner && !p.HasTrayEnabled && p.TrayDot));
                if (dot == pc.TrayDot) continue;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await pc.Send(new ClientAction { TrayDot = dot }, timeout.Token);
                    pc.TrayDot = dot;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // A busy PC must not hold up the other tabs indefinitely.
                }
                catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or ObjectDisposedException)
                {
                    // A disconnected agent drops its dot locally.
                }
            }
        }
        finally { _trayLock.Release(); }
    }

    public IReadOnlyCollection<string> ConnectedIds => _connections.Keys.ToList();

    /// <summary>
    /// Actions and notifications must reach the same PC. The caller reads the owners once per batch,
    /// most recently seen first. A secondary game must not claim an unidentified PC.
    /// </summary>
    public string? SelectClient(string accountId, IReadOnlyCollection<string> connected, IReadOnlyList<(string ClientId, string? AccountId)> known)
    {
        string? latest = null;
        foreach (var client in known)
        {
            if (client.AccountId != accountId) continue;
            if (IsPlayingOn(client.ClientId, accountId)) return client.ClientId;
            latest ??= client.ClientId;
        }
        if (latest is not null || IsPlaying(accountId)) return latest;
        return known.FirstOrDefault(c => c.AccountId is null).ClientId
            ?? connected.Where(id => known.All(c => c.ClientId != id)).Order(StringComparer.Ordinal).FirstOrDefault();
    }

    /// <summary>The connected apps whose PC reports the game running.</summary>
    public IReadOnlyList<string> GameRunningIds => _connections.Where(c => c.Value.EffectiveGameRunning).Select(c => c.Key).ToList();

    /// <summary>Whether this is still the connection that speaks for the PC, not one a reconnect has replaced.</summary>
    public bool IsCurrent(string clientId, object? connection) =>
        connection is not null && _connections.TryGetValue(clientId, out var current) && ReferenceEquals(current, connection);

    /// <summary>
    /// Where the VRChat clients on this PC are now, the last to enter first. A replaced connection that is
    /// still working through what it had received does not change what the new one said.
    /// </summary>
    public void SetPlaying(string clientId, object? connection, IReadOnlyList<PlayedInstance> playing)
    {
        if (_connections.TryGetValue(clientId, out var current) && ReferenceEquals(current, connection)) current.Playing = playing;
    }

    /// <summary>
    /// Whether a connected PC runs the game in this account. A PC is one account's
    /// (game_log_clients.account_id), but a second client on it may play in another (upstream #1989).
    /// </summary>
    public bool IsPlaying(string accountId) => _connections.Values.Any(c => Plays(c, accountId));

    /// <summary>Whether this PC runs the game in this account.</summary>
    public bool IsPlayingOn(string clientId, string accountId) => _connections.TryGetValue(clientId, out var c) && Plays(c, accountId);

    private static bool Plays(Connection c, string accountId) => c.EffectiveGameRunning && c.Playing.Any(p => p.AccountId == accountId && !p.LogOff);

    /// <summary>
    /// Whether VRChat runs on this PC in another account than this one, or in one its log has not named
    /// yet beside another client. VRChat has one URL pipe per PC and nothing says which client answers it,
    /// so a link meant for this account may then reach the other one's game. An account's log being
    /// turned off does not matter here: its game is there all the same.
    /// </summary>
    public bool OthersPlayOn(string clientId, string accountId) =>
        _connections.TryGetValue(clientId, out var c) && c.GameRunning
        && c.Playing.Any(p => p.AccountId != accountId && (p.AccountId is not null || c.Playing.Count > 1));

    /// <summary>
    /// The one game this PC runs, signed in and in an instance; null when there is any doubt which
    /// is meant: another client on the PC, even one its log has not named an account for, or the
    /// same account playing on another PC as well.
    /// </summary>
    public SoleGame? SoleGameOn(string clientId)
    {
        if (!_connections.TryGetValue(clientId, out var c) || !c.EffectiveGameRunning) return null;
        if (c.Playing is not [{ AccountId: { } accountId, Location: { } location, LogOff: false }]) return null;
        if (_connections.Any(o => o.Key != clientId && o.Value.GameRunning && o.Value.Playing.Any(p => p.AccountId == accountId))) return null;
        return new SoleGame(c.Run, accountId, location);
    }

    /// <summary>A PC that explicitly accepts desktop toasts for a secondary running account.</summary>
    public bool AcceptsSecondaryToasts(string clientId, string accountId) =>
        _connections.TryGetValue(clientId, out var c) && c.SecondaryGameToasts && c.EffectiveGameRunning
        && c.Playing.Any(p => p.AccountId == accountId);

    /// <summary>The instance the account's game is in on whichever PC runs it; null when none does or it is in none.</summary>
    public string? PlayingLocation(string accountId) =>
        _connections.Values.Where(c => c.EffectiveGameRunning).SelectMany(c => c.Playing).FirstOrDefault(p => p.AccountId == accountId && p.Location is not null)?.Location;

    /// <summary>Where the clients on the other PCs are: their logs say who leaves those instances.</summary>
    public IEnumerable<PlayedInstance> PlayedElsewhere(string clientId) =>
        _connections.Where(c => c.Key != clientId && c.Value.EffectiveGameRunning).SelectMany(c => c.Value.Playing);

    public object Attach(ClientHello hello, Func<ClientAction, CancellationToken, Task> send)
    {
        var clientId = hello.ClientId;
        var connection = new Connection(hello, send);
        _connections[clientId] = connection;
        StatusChanged?.Invoke(null);
        bus.Publish(LiveEvents.Desktop(clientId, connected: true, gameRunning: false));
        return connection;
    }

    public void Detach(string clientId, object connection)
    {
        if (!_connections.TryRemove(new KeyValuePair<string, Connection>(clientId, (Connection)connection))) return;
        foreach (var (id, pending) in _pending)
            if (pending.ClientId == clientId && _pending.TryRemove(id, out _)) pending.Answer.TrySetResult(null);
        StatusChanged?.Invoke(null);
        bus.Publish(LiveEvents.Desktop(clientId, connected: false, gameRunning: false));
    }

    // An unassigned PC can be selected by any account. Connecting, disconnecting
    // or changing owners can also change which PC answers another account.
    internal event Action<string?>? StatusChanged;

    internal void PublishStatus(string clientId, bool running, bool noVr = false)
    {
        StatusChanged?.Invoke(_connections.GetValueOrDefault(clientId)?.AccountId);
        bus.Publish(LiveEvents.Desktop(clientId, connected: true, running, noVr));
    }

    public void SetIpcListening(string clientId, object connection, bool listening)
    {
        if (!_connections.TryGetValue(clientId, out var current) || !ReferenceEquals(current, connection)
            || !current.Capabilities.Contains("ipc") || current.IpcListening == listening) return;
        current.IpcListening = listening;
        PublishStatus(clientId, current.EffectiveGameRunning);
    }

    public void SetGameState(string clientId, object connection, GameState state)
    {
        if (!_connections.TryGetValue(clientId, out var current) || !ReferenceEquals(current, connection)) return;
        current.GameRunning = state.Running;
        current.SteamVrRunning = state.SteamvrRunning;
        current.HmdAfk = state.HmdAfk;
        current.LaunchArguments = state.LaunchArguments;
        PublishStatus(clientId, current.EffectiveGameRunning);
    }

    /// <summary>
    /// Whether the PC's account turned its game log off. The state the agent reported is kept, so
    /// turning it back on while VRChat runs shows the game running again without a new report.
    /// </summary>
    public void SetGameLogDisabled(string clientId, bool disabled)
    {
        if (!_connections.TryGetValue(clientId, out var current) || current.GameLogDisabled == disabled) return;
        current.GameLogDisabled = disabled;
        PublishStatus(clientId, current.EffectiveGameRunning);
    }

    public DesktopClient? Get(string clientId) =>
        _connections.TryGetValue(clientId, out var c)
            ? new DesktopClient(clientId, c.Name, c.EffectiveGameRunning, c.SteamVrRunning, c.ReportedCapabilities, c.Os, c.Folders, c.UtcOffsetMinutes, c.HmdAfk, c.LaunchArguments, c.GameLogDisabled)
            : null;

    public void Complete(ActionResult result)
    {
        if (_pending.TryRemove(result.RequestId, out var pending)) pending.Answer.TrySetResult(result);
    }

    // Queue locations can contain invite tokens. Only send to a PC that has
    // identified this account, never the fallback PC for interactive actions.
    internal async Task AnnounceQueueAsync(string accountId, string state, QueuedInstance queue, CancellationToken ct)
    {
        var action = new ClientAction
        {
            SendIpc = new SendIpc
            {
                Type = "VrcxMessage",
                MsgType = "InstanceQueue",
                Data = JsonSerializer.Serialize(new
                {
                    state, location = queue.Location, position = queue.Position, queueSize = queue.QueueSize,
                    worldName = queue.WorldName, groupName = queue.GroupName,
                }),
            },
        };
        foreach (var connection in _connections.Values)
            if (connection.AccountId == accountId && connection.Capabilities.Contains("ipc"))
                await PostAsync(connection, action, ct);
    }

    /// <summary>Sends an action nobody answers. False when the app is not connected.</summary>
    public async Task<bool> PostAsync(string clientId, ClientAction action, CancellationToken ct)
    {
        if (!_connections.TryGetValue(clientId, out var connection)) return false;
        return await PostAsync(connection, action, ct);
    }

    /// <summary>The same, only while <paramref name="connection"/> is still the PC's.</summary>
    public async Task<bool> PostAsync(string clientId, object connection, ClientAction action, CancellationToken ct) =>
        IsCurrent(clientId, connection) && await PostAsync((Connection)connection, action, ct);

    private static async Task<bool> PostAsync(Connection connection, ClientAction action, CancellationToken ct)
    {
        try
        {
            await connection.Send(action, ct);
            return true;
        }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or ObjectDisposedException)
        {
            // The socket closed under it; the app is going away.
            return false;
        }
    }

    /// <summary>Sends an action and waits for its result. Null when the app went away or never answered.</summary>
    public async Task<ActionResult?> RequestAsync(string clientId, ClientAction action, CancellationToken ct, TimeSpan? timeout = null)
    {
        if (!_connections.TryGetValue(clientId, out var connection)) return null;
        action.RequestId = Guid.NewGuid().ToString("N");
        var pending = new Pending(clientId, new TaskCompletionSource<ActionResult?>(TaskCreationOptions.RunContinuationsAsynchronously));
        _pending[action.RequestId] = pending;
        try
        {
            await connection.Send(action, ct);
            return await pending.Answer.Task.WaitAsync(timeout ?? AnswerTimeout, ct);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _pending.TryRemove(action.RequestId, out _);
        }
    }
}
