using System.Collections.Concurrent;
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
/// The desktop apps holding a live socket, and the way to ask one to do something on its PC.
/// Only the latest connection of a client id counts, so a reconnect replaces the old socket.
/// </summary>
public sealed class DesktopClients(ILiveEventBus bus)
{
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    private sealed class Connection(ClientHello hello, Func<ClientAction, CancellationToken, Task> send)
    {
        public string? Name { get; } = hello.ClientName;
        public IReadOnlyList<string> Capabilities { get; } =
            hello.Capabilities.Where(c => c != Capability.Unspecified).Select(DesktopClient.CapabilityName).Distinct().ToList();
        public string? Os { get; } = string.IsNullOrEmpty(hello.Os) ? null : hello.Os;
        public AgentFolders? Folders { get; } = hello.Folders;
        public int UtcOffsetMinutes { get; } = hello.UtcOffsetMinutes;
        public Func<ClientAction, CancellationToken, Task> Send { get; } = send;
        public string? AccountId { get; set; }
        public bool TrayDot { get; set; }
        public bool? IpcListening { get; set; }
        public IReadOnlyList<string> ReportedCapabilities => IpcListening is { } listening
            ? [.. Capabilities, listening ? "ipc_listening" : "ipc_waiting"] : Capabilities;
        public bool GameRunning { get; set; }
        public bool SteamVrRunning { get; set; }
        public bool HmdAfk { get; set; }
        public string LaunchArguments { get; set; } = "";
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
        if (page is null || page.AccountId.Length == 0)
        {
            if (!_pages.TryRemove(socket, out _)) return;
        }
        else _pages[socket] = page;
        await RefreshTrayAsync(ct);
    }

    public async Task SetOwnerAsync(string clientId, object connection, string? accountId, CancellationToken ct)
    {
        if (!_connections.TryGetValue(clientId, out var current) || !ReferenceEquals(current, connection) || current.AccountId == accountId) return;
        current.AccountId = accountId;
        await RefreshTrayAsync(ct);
    }

    // One tab clearing its dot must not clear another tab's unread indication.
    private async Task RefreshTrayAsync(CancellationToken ct)
    {
        await _trayLock.WaitAsync(ct);
        try
        {
            foreach (var (_, pc) in _connections)
            {
                if (!pc.Capabilities.Contains("tray")) continue;
                var dot = pc.AccountId is { } owner && _pages.Any(p => p.Value.AccountId == owner && p.Value.TrayDot);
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

    /// <summary>The connected apps whose PC reports the game running.</summary>
    public IReadOnlyList<string> GameRunningIds => _connections.Where(c => c.Value.EffectiveGameRunning).Select(c => c.Key).ToList();

    public object Attach(ClientHello hello, Func<ClientAction, CancellationToken, Task> send)
    {
        var clientId = hello.ClientId;
        var connection = new Connection(hello, send);
        _connections[clientId] = connection;
        bus.Publish(LiveEvents.Desktop(clientId, connected: true, gameRunning: false));
        return connection;
    }

    public void Detach(string clientId, object connection)
    {
        if (!_connections.TryRemove(new KeyValuePair<string, Connection>(clientId, (Connection)connection))) return;
        foreach (var (id, pending) in _pending)
            if (pending.ClientId == clientId && _pending.TryRemove(id, out _)) pending.Answer.TrySetResult(null);
        bus.Publish(LiveEvents.Desktop(clientId, connected: false, gameRunning: false));
    }

    public void SetIpcListening(string clientId, object connection, bool listening)
    {
        if (!_connections.TryGetValue(clientId, out var current) || !ReferenceEquals(current, connection)
            || !current.Capabilities.Contains("ipc") || current.IpcListening == listening) return;
        current.IpcListening = listening;
        bus.Publish(LiveEvents.Desktop(clientId, connected: true, current.EffectiveGameRunning));
    }

    public void SetGameState(string clientId, object connection, GameState state)
    {
        if (!_connections.TryGetValue(clientId, out var current) || !ReferenceEquals(current, connection)) return;
        current.GameRunning = state.Running;
        current.SteamVrRunning = state.SteamvrRunning;
        current.HmdAfk = state.HmdAfk;
        current.LaunchArguments = state.LaunchArguments;
        bus.Publish(LiveEvents.Desktop(clientId, connected: true, current.EffectiveGameRunning));
    }

    /// <summary>
    /// Whether the PC's account turned its game log off. The state the agent reported is kept, so
    /// turning it back on while VRChat runs shows the game running again without a new report.
    /// </summary>
    public void SetGameLogDisabled(string clientId, bool disabled)
    {
        if (!_connections.TryGetValue(clientId, out var current) || current.GameLogDisabled == disabled) return;
        current.GameLogDisabled = disabled;
        bus.Publish(LiveEvents.Desktop(clientId, connected: true, current.EffectiveGameRunning));
    }

    public DesktopClient? Get(string clientId) =>
        _connections.TryGetValue(clientId, out var c)
            ? new DesktopClient(clientId, c.Name, c.EffectiveGameRunning, c.SteamVrRunning, c.ReportedCapabilities, c.Os, c.Folders, c.UtcOffsetMinutes, c.HmdAfk, c.LaunchArguments, c.GameLogDisabled)
            : null;

    public void Complete(ActionResult result)
    {
        if (_pending.TryRemove(result.RequestId, out var pending)) pending.Answer.TrySetResult(result);
    }

    /// <summary>Sends an action nobody answers. False when the app is not connected.</summary>
    public async Task<bool> PostAsync(string clientId, ClientAction action, CancellationToken ct)
    {
        if (!_connections.TryGetValue(clientId, out var connection)) return false;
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
