using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using VRCX.API.Jobs;
using VRCX.API.Services;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Testing.Desktop;
using VRCX.Testing.FakeVrchat;
using VRCX.Testing.Infrastructure;
using VRCX.Testing.Live;
using VRCX.Testing.Pipeline;

namespace VRCX.Testing;

public sealed record ScenarioOptions
{
    public bool Local { get; init; }
    /// <summary>Serve on Kestrel at this port (0 picks one) instead of an in-memory TestServer. For browser tests.</summary>
    public int? KestrelPort { get; init; }

    /// <summary>Where the scenario clock starts. Defaults to the real now, so timestamps agree with code that reads DateTimeOffset.UtcNow.</summary>
    public DateTimeOffset? StartTime { get; init; }

    /// <summary>Extra service replacements, applied after the scenario's own (a fake image fetcher, say).</summary>
    public Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? ConfigureServices { get; init; }

    /// <summary>Turn on the MCP endpoint (VRCX__MCP__ENABLED), which is off by default. See <see cref="VrcxScenario.ConnectMcpAsync"/>.</summary>
    public bool EnableMcp { get; init; }

    /// <summary>Give the server a database with no schema, as on its first start, instead of a migrated one.</summary>
    public bool EmptyDatabase { get; init; }

    /// <summary>
    /// Run the single-instance guard (off by default: each scenario has a database of its own).
    /// For tests of the guard, with <see cref="VrcxScenario.StartAnotherServerAsync"/>.
    /// </summary>
    public bool SingleInstanceGuard { get; init; }

    /// <summary>How long a server that finds the database held waits before it gives up. Short, so a test of the refusal is quick.</summary>
    public TimeSpan SingleInstanceWait { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>How often the guard's connection is checked.</summary>
    public TimeSpan SingleInstanceCheck { get; init; } = TimeSpan.FromMilliseconds(200);
}

/// <summary>
/// One isolated VRCX server with everything around it faked: its own Postgres database and Redis
/// database (from containers shared by the test run), the real API host, a stateful fake VRChat
/// API (<see cref="Vrchat"/>), the pipeline (<see cref="Pipeline"/>), desktop apps shipping game
/// logs (<see cref="ConnectDesktopAsync"/>), browsers listening to live events
/// (<see cref="ConnectLiveAsync"/>) and the clock (<see cref="Time"/>). Scenarios share nothing,
/// so tests using them can run in parallel. See server/Testing/README.md.
/// </summary>
/// <example>
/// <code>
/// await using var app = await VrcxScenario.StartAsync();
/// var alice = app.Vrchat.Friend("usr_alice", "Alice");
/// await app.LoginAsync();
/// await using var live = await app.ConnectLiveAsync();
/// await app.Pipeline.FriendOnlineAsync(alice, "wrld_a:1~region(eu)");
/// var presence = await live.WaitForAsync&lt;PresenceChanged&gt;(p =&gt; p.UserId == alice.Id);
/// </code>
/// </example>
public sealed class VrcxScenario : IAsyncDisposable
{
    public const string ApiToken = "vrcx-scenario-api-token";

    private readonly ScenarioOptions _options;
    private readonly List<IAsyncDisposable> _sockets = [];
    private TestDatabase _database = null!;
    private TestRedis _redis = null!;
    private ScenarioHost? _host;
    private string _imageDirectory = null!;
    private PipelineService? _pipelineService;
    private HttpClient? _api;

    private VrcxScenario(ScenarioOptions options)
    {
        _options = options;
        Time = new ScenarioClock(options.StartTime);
        Vrchat = new FakeVrchatApi(Time);
        Pipeline = new FakePipeline(this);
        Jobs = new ScenarioJobs(this);
    }

    public static async Task<VrcxScenario> StartAsync(ScenarioOptions? options = null)
    {
        // A 401 is checked again before a session is dropped; no need to wait for that in tests.
        Common.Services.Sessions.AccountSessionManager.ConfirmDelay = TimeSpan.Zero;
        // Nor for the auto-login delay setting: its events still carry the seconds.
        Common.Services.Sessions.AccountSessionManager.AutoLoginDelayUnit = TimeSpan.Zero;
        var scenario = new VrcxScenario(options ?? new ScenarioOptions());
        try
        {
            scenario._imageDirectory = Path.Combine(Path.GetTempPath(), "vrcx-scenario-images-" + Guid.NewGuid().ToString("N"));
            if (scenario._options.Local)
            {
                Directory.CreateDirectory(scenario._imageDirectory);
                await File.WriteAllTextAsync(Path.Combine(scenario._imageDirectory, "api-token"), ApiToken);
            }
            else
            {
                var database = SharedContainers.CreateDatabaseAsync(scenario._options.EmptyDatabase);
                var redis = SharedContainers.RentRedisAsync();
                scenario._database = await database;
                scenario._redis = await redis;
            }
            await scenario.StartHostAsync();
        }
        catch
        {
            await scenario.DisposeAsync();
            throw;
        }
        return scenario;
    }

    // A stopped scenario has let go of its host; using it afterwards should say so.
    private ScenarioHost Host => _host ?? throw new ObjectDisposedException(nameof(VrcxScenario));

    private async Task StartHostAsync()
    {
        _host = await ScenarioHost.StartAsync(new ScenarioHostSettings(
            _database?.ConnectionString ?? "", _redis?.ConnectionString ?? "", ApiToken, _imageDirectory, Vrchat, Time, Logs, _options.KestrelPort, _options.ConfigureServices, Syncs, _options.EnableMcp, Sql, Webhooks, _options.EmptyDatabase, _options.SingleInstanceGuard, _options.SingleInstanceWait, _options.SingleInstanceCheck, _options.Local));
        _pipelineService = null;
        _api = null;
        // The notification router hears events from the moment it exists; its loop is a hosted
        // service, which a scenario does not run, so it is made here and driven by Jobs.NotificationsAsync.
        _ = _host.Services.GetRequiredService<Common.Features.Notifications.Routing.NotificationRouter>();
    }

    // ---- the pieces ------------------------------------------------------

    /// <summary>The fake api.vrchat.cloud. Add users, friends, worlds ... here before logging in.</summary>
    public FakeVrchatApi Vrchat { get; }

    /// <summary>The fake pipeline websocket: push frames as VRChat would.</summary>
    public FakePipeline Pipeline { get; }

    /// <summary>
    /// The scenario clock (wall clock plus an offset), registered as the server's TimeProvider.
    /// The pipeline ingestor, the fake desktop's log timestamps, the fake VRChat's notification
    /// times and <see cref="ScenarioJobs.SweepPendingPresenceAsync"/> follow it, including its
    /// jumps; code still reading DateTimeOffset.UtcNow directly sees only the wall clock.
    /// </summary>
    public ScenarioClock Time { get; }

    /// <summary>Scheduled work the background services and Hangfire would run, run on demand.</summary>
    public ScenarioJobs Jobs { get; }

    /// <summary>The friend and full syncs the server has run; a login through <see cref="Api"/> waits for its initial one.</summary>
    public SyncTracker Syncs { get; } = new();

    /// <summary>The SQL commands the server sent (one per round trip), for bounding a flow's queries.</summary>
    public SqlCommandCounter Sql { get; } = new();

    /// <summary>
    /// Where the owner's webhooks end: every POST the server makes to a webhook address, with the
    /// answers and the name resolution a test sets. Nothing goes to the network.
    /// </summary>
    public FakeWebhookReceiver Webhooks { get; } = new();

    /// <summary>What the server logged.</summary>
    public CapturedLogs Logs { get; } = new();

    public IServiceProvider Services => Host.Services;

    /// <summary>The in-memory test server (not available with Kestrel).</summary>
    public Microsoft.AspNetCore.TestHost.TestServer Server => Host.Server;

    public TestDatabase Database => _database;

    /// <summary>The account <see cref="LoginAsync"/> logged in, which the account helpers default to.</summary>
    public string? AccountId { get; private set; }

    /// <summary>Kestrel's address when <see cref="ScenarioOptions.KestrelPort"/> was set.</summary>
    public Uri BaseAddress => Host.ClientOptions.BaseAddress;

    /// <summary>An HTTP client with the server's API token, as the web UI calls the API.</summary>
    public HttpClient Api => _api ??= CreateClient();

    public HttpClient CreateClient(bool authenticated = true)
    {
        // No redirect or cookie handling, as a browser's fetch to the API sees it; a login returns
        // only once the full sync it starts in the background is done (see SyncTracker).
        var client = Host.CreateDefaultClient(Host.ClientOptions.BaseAddress, new SettleAfterLoginHandler(Syncs));
        if (authenticated) client.DefaultRequestHeaders.Add(Common.Constants.AuthConstants.ApiTokenHeaderName, ApiToken);
        return client;
    }

    /// <summary>A context on the scenario's database, for arranging and asserting rows.</summary>
    public VrcxContext CreateDbContext() => Services.GetRequiredService<IDbContextFactory<VrcxContext>>().CreateDbContext();

    internal PipelineService PipelineService => _pipelineService ??= ActivatorUtilities.CreateInstance<PipelineService>(Services);

    // ---- common steps ------------------------------------------------------

    /// <summary>
    /// Logs the server into the fake VRChat as <see cref="FakeVrchatApi.Me"/> (creating a default
    /// "usr_me" when none was set) and, unless told not to, runs the full sync the UI triggers
    /// right after a login.
    /// </summary>
    public async Task<string> LoginAsync(bool sync = true)
    {
        var me = Vrchat.Me ?? Vrchat.SetMe();
        var response = await Api.PostAsJsonAsync("/1/accounts/login", new { username = (string?)me.Json["username"] ?? "me", password = "test-password" });
        await EnsureSuccessAsync(response, "login");
        AccountId = me.Id;
        if (sync) await SyncAsync();
        return me.Id;
    }

    /// <summary>POST /1/accounts/{id}/sync: friends, groups, favorites, moderations, notes and notifications.</summary>
    public async Task SyncAsync()
    {
        var response = await Api.PostAsync(AccountPath("sync"), null);
        await EnsureSuccessAsync(response, "sync");
    }

    /// <summary>"/1/accounts/{account}/{rest}".</summary>
    public string AccountPath(string rest = "") =>
        $"/1/accounts/{AccountId ?? throw new InvalidOperationException("Log in first")}{(rest.Length > 0 ? "/" + rest : "")}";

    /// <summary>GET as JSON; fails with the body when the status is not a success.</summary>
    public async Task<JsonElement> GetJsonAsync(string path)
    {
        var response = await Api.GetAsync(path);
        await EnsureSuccessAsync(response, "GET " + path);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    public static async Task EnsureSuccessAsync(HttpResponseMessage response, string what)
    {
        if (response.IsSuccessStatusCode) return;
        var body = await response.Content.ReadAsStringAsync();
        throw new HttpRequestException($"{what} answered {(int)response.StatusCode} {response.StatusCode}: {body}", null, response.StatusCode);
    }

    /// <summary>The status and the problem type (<c>Domain.Reason</c>) a request was refused with.</summary>
    public static async Task<(HttpStatusCode Status, string Type)> ProblemAsync(Task<HttpResponseMessage> request)
    {
        var response = await request;
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (response.StatusCode, body.GetProperty("type").GetString()!);
    }

    /// <summary>
    /// Reads until <paramref name="ready"/> holds for what was read, every 50 ms, for 10 seconds unless
    /// told otherwise. It hands back the last read either way, so the test's own assertion says what was wrong.
    /// </summary>
    public static async Task<T> EventuallyAsync<T>(Func<Task<T>> read, Func<T, bool> ready, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (true)
        {
            var value = await read();
            if (ready(value) || DateTime.UtcNow >= deadline) return value;
            await Task.Delay(50);
        }
    }

    /// <summary>Waits the same way for a condition, and says whether it came to hold.</summary>
    public static Task<bool> EventuallyAsync(Func<Task<bool>> condition, TimeSpan? timeout = null) => EventuallyAsync(condition, held => held, timeout);

    /// <inheritdoc cref="EventuallyAsync(Func{Task{bool}}, TimeSpan?)"/>
    public static Task<bool> EventuallyAsync(Func<bool> condition, TimeSpan? timeout = null) => EventuallyAsync(() => Task.FromResult(condition()), timeout);

    /// <summary>A browser's live connection to /1/ws.</summary>
    public async Task<LiveClient> ConnectLiveAsync()
    {
        var client = await LiveClient.ConnectAsync(await OpenSocketAsync());
        lock (_sockets) _sockets.Add(client);
        return client;
    }

    /// <summary>
    /// A desktop app connecting from a PC that runs VRChat. With signedInAs it first ships the "User
    /// Authenticated" line, as the app does at the top of every log, so the server knows whose PC it is.
    /// The settings the server pushes for that sign-in are taken here, so the next ones a test waits for
    /// are those it caused; a reconnect's, which come with the hello, are left for the test.
    /// </summary>
    public async Task<FakeDesktop> ConnectDesktopAsync(string clientId = "pc-test", string? signedInAs = null, bool muteEvents = true, IEnumerable<VRCX.Common.Live.Capability>? capabilities = null, string os = "windows", string preferredGameAccount = "", bool secondaryGameToasts = false)
    {
        var desktop = await FakeDesktop.ConnectAsync(await OpenSocketAsync(), clientId, Time, muteEvents, capabilities, os, preferredGameAccount, secondaryGameToasts);
        lock (_sockets) _sockets.Add(desktop);
        var account = signedInAs ?? AccountId;
        if (account is not null)
        {
            var name = Vrchat.Me?.Id == account ? Vrchat.Me.DisplayName : account;
            await desktop.SendLogAsync(GameLog.UserAuthenticated(account, name));
            if (string.IsNullOrEmpty(desktop.Resume?.AccountId)
                && desktop.Received.Any(m => m.MessageCase == VRCX.Common.Live.ServerMessage.MessageOneofCase.Action && m.Action.ActionCase == VRCX.Common.Live.ClientAction.ActionOneofCase.ApplyAgentSettings))
                await desktop.NextAgentSettingsAsync();
        }
        return desktop;
    }

    /// <summary>
    /// An AI assistant's MCP client on /1/mcp (streamable HTTP), sending the API token as
    /// <c>Authorization: Bearer</c> the way MCP clients do. Needs <see cref="ScenarioOptions.EnableMcp"/>.
    /// Give it an MCP token's secret to connect as an assistant that is bound to one account.
    /// </summary>
    public async Task<McpClient> ConnectMcpAsync(string token = ApiToken)
    {
        var http = CreateClient(authenticated: false);
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/1/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            Name = "vrcx-scenario",
        }, http, ownsHttpClient: true);
        var client = await McpClient.CreateAsync(transport);
        // The client closes its session; the transport owns the HttpClient.
        lock (_sockets) _sockets.AddRange([client, transport]);
        return client;
    }

    private async Task<System.Net.WebSockets.WebSocket> OpenSocketAsync()
    {
        if (_options.KestrelPort is not null)
        {
            var socket = new System.Net.WebSockets.ClientWebSocket();
            socket.Options.SetRequestHeader(Common.Constants.AuthConstants.ApiTokenHeaderName, ApiToken);
            var uri = new UriBuilder(BaseAddress) { Scheme = BaseAddress.Scheme == "https" ? "wss" : "ws", Path = "/1/ws" }.Uri;
            await socket.ConnectAsync(uri, CancellationToken.None);
            return socket;
        }
        var client = Host.Server.CreateWebSocketClient();
        client.ConfigureRequest = request => request.Headers[Common.Constants.AuthConstants.ApiTokenHeaderName] = ApiToken;
        return await client.ConnectAsync(new Uri(Host.Server.BaseAddress, "/1/ws"), CancellationToken.None);
    }

    /// <summary>
    /// Stops the server and starts a new one on the same database, Redis and fake VRChat, as a
    /// redeploy or crash would. Open sockets are closed; sessions resume from the accounts table.
    /// </summary>
    public async Task RestartAsync()
    {
        await CloseSocketsAsync();
        await Host.DisposeAsync();
        // Local mode lets go of its profile as Program returns, which can be a moment after the host is gone.
        if (_options.Local) await EventuallyAsync(() => !IsHeld(Path.Combine(_imageDirectory, "server.lock")));
        await StartHostAsync();

        static bool IsHeld(string path)
        {
            try
            {
                using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return false;
            }
            catch (IOException)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Starts a second server on this scenario's database, Redis and fake VRChat while the first is
    /// still running, as a second container would. With <see cref="ScenarioOptions.SingleInstanceGuard"/>
    /// the start fails once the wait is over. Dispose the result to stop it.
    /// </summary>
    public async Task<IAsyncDisposable> StartAnotherServerAsync() =>
        await ScenarioHost.StartAsync(new ScenarioHostSettings(
            _database?.ConnectionString ?? "", _redis?.ConnectionString ?? "", ApiToken, _imageDirectory, Vrchat, Time, Logs, null, _options.ConfigureServices, Syncs, _options.EnableMcp, Sql, Webhooks,
            Migrate: false, _options.SingleInstanceGuard, _options.SingleInstanceWait, _options.SingleInstanceCheck, _options.Local));

    private async Task CloseSocketsAsync()
    {
        List<IAsyncDisposable> sockets;
        lock (_sockets)
        {
            sockets = _sockets.ToList();
            _sockets.Clear();
        }
        foreach (var socket in sockets) await socket.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await CloseSocketsAsync();
        _api?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        if (_redis is not null) await _redis.DisposeAsync();
        if (_database is not null) await _database.DisposeAsync();
        // Whatever holds a stopped scenario (a test class, a class data source, a closure the runner
        // keeps) may hold it until the run ends. Let go of the host and of what was recorded, or every test's server and its requests,
        // log lines and SQL text stay in memory for as long.
        _api = null;
        _pipelineService = null;
        _host = null;
        _redis = null!;
        _database = null!;
        Vrchat.ClearRequests();
        Logs.Clear();
        Sql.Reset();
        Webhooks.Clear();
        try
        {
            if (_imageDirectory is not null && Directory.Exists(_imageDirectory)) Directory.Delete(_imageDirectory, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

/// <summary>The scheduled work, run once on demand instead of by its timer.</summary>
public sealed class ScenarioJobs(VrcxScenario scenario)
{
    /// <summary>The 5-minute Hangfire current user refresh (FriendSyncJob), which diffs the friend list only when it is over an hour old.</summary>
    public Task<int> FriendSyncAsync() =>
        ActivatorUtilities.CreateInstance<FriendSyncJob>(scenario.Services).Execute();

    /// <summary>The hourly Hangfire full sync (FullSyncJob) for every live account.</summary>
    public Task<int> FullSyncAsync() =>
        ActivatorUtilities.CreateInstance<FullSyncJob>(scenario.Services).Execute();

    /// <summary>
    /// One tick of the pending offline/active timer (PendingPresenceService) at the scenario
    /// clock's now. Advance <see cref="VrcxScenario.Time"/> past PresenceDebouncer.Delay (170 s)
    /// first for a held transition to apply. Returns how many were applied.
    /// </summary>
    public Task<int> SweepPendingPresenceAsync() =>
        scenario.Services.GetRequiredService<PresenceDebouncer>().SweepAsync(scenario.Time.GetUtcNow(), CancellationToken.None);

    /// <summary>One tick of the profile refresh loop (ProfileRefreshService) for an account: a never-fetched player in its instance, else the stalest friend.</summary>
    public Task ProfileRefreshAsync(string? accountId = null) =>
        ActivatorUtilities.CreateInstance<ProfileRefreshService>(scenario.Services)
            .RefreshOneAsync(accountId ?? scenario.AccountId ?? throw new InvalidOperationException("Log in first"), CancellationToken.None);

    /// <summary>One tick of the stub refresh (StubRefreshService) through the logged-in account. Returns how many stubs were filled in.</summary>
    public Task<int> StubRefreshAsync() =>
        ActivatorUtilities.CreateInstance<StubRefreshService>(scenario.Services)
            .RefreshBatchAsync(scenario.AccountId ?? throw new InvalidOperationException("Log in first"), CancellationToken.None);

    /// <summary>One tick of the auto status loop (AutoStatusService) for an account.</summary>
    public Task<string?> AutoStatusAsync(string? accountId = null) =>
        scenario.Services.GetRequiredService<Common.Services.Automation.AccountAutomation>()
            .UpdateStatusAsync(accountId ?? scenario.AccountId ?? throw new InvalidOperationException("Log in first"), CancellationToken.None);

    /// <summary>
    /// One pass of the status rules loop (StatusAutomationService): every account something asked
    /// to be evaluated, and whose deferred write is due at the scenario clock's now. Returns what
    /// each evaluation did; empty when nothing asked.
    /// </summary>
    public Task<IReadOnlyList<Common.Features.StatusAutomation.StatusRunResult>> StatusRulesAsync() =>
        scenario.Services.GetRequiredService<Common.Features.StatusAutomation.StatusAutomationRunner>().RunPendingAsync(CancellationToken.None);

    /// <summary>
    /// One pass of the notification router's loop (NotificationRouterService): every event published
    /// since the last pass is decided and delivered as one batch. Returns what went where.
    /// </summary>
    public Task<IReadOnlyList<Common.Features.Notifications.Routing.RoutedNotification>> NotificationsAsync() =>
        scenario.Services.GetRequiredService<Common.Features.Notifications.Routing.NotificationRouter>().RunPendingAsync(CancellationToken.None);

    /// <summary>The minute's Hangfire tick of the status rules (StatusAutomationTickJob). Returns how many accounts were written to.</summary>
    public Task<int> StatusRulesTickAsync() =>
        ActivatorUtilities.CreateInstance<StatusAutomationTickJob>(scenario.Services).Execute();
}
