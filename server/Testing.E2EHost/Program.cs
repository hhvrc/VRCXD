using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using VRCX.Common.Live;
using VRCX.Common.Services.Ingestion;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VRCX.Testing.FakeVrchat;

// The server the client's Playwright tests run against (client/e2e). One VrcxScenario on a real
// port with a seeded fake account, plus a control API on a second port for pushing pipeline
// frames. Usage: dotnet run --project server/Testing.E2EHost -- [apiPort] [controlPort]
// (defaults 5299 and 5298). Prints "VRCX_E2E_READY <url>" once the account is logged in.
var apiPort = args.Length > 0 ? int.Parse(args[0]) : 5299;
var controlPort = args.Length > 1 ? int.Parse(args[1]) : 5298;

await using var app = await VrcxScenario.StartAsync(new ScenarioOptions
{
    KestrelPort = apiPort,
    EnableMcp = Environment.GetEnvironmentVariable("VRCXD_E2E_MCP") == "1",
    Local = Environment.GetEnvironmentVariable("VRCXD_E2E_SQLITE") == "1",
});

var world = app.Vrchat.World("wrld_e2e_lobby", "E2E Lobby");
app.Vrchat.SetMe("usr_e2e_me", "E2E Tester");
var alice = app.Vrchat.Friend("usr_e2e_alice", "Alice Example", u => u.OnlineAt($"{world.Id}:1001~region(eu)").Status("join me", "around"));
var bob = app.Vrchat.Friend("usr_e2e_bob", "Bob Example", u => u.Offline());
var carol = app.Vrchat.Friend("usr_e2e_carol", "Carol Example", u => u.Active());
// The account's own avatar, so its pop-up offers the owner's actions (Rename and the like).
app.Vrchat.Avatar("avtr_e2e_mine", "E2E Avatar", a => a.Author("usr_e2e_me", "E2E Tester"));
// Emojis in the account's inventory, one its own and two of VRChat's, for the Emoji Slots editor.
// Every other inventory read finds nothing: a 404 there would stop the server asking for any of
// them for 15 minutes, as the original's request layer does.
app.Vrchat
    .Json("inventory", """{"data":[]}""")
    .Json("inventory?n=100&offset=0&order=newest&types=emoji&archived=false", """
        {"data":[
          {"id":"inv_e2e_mine","name":"E2E Mine","flags":["ugc"],"imageUrl":"https://api.vrchat.cloud/api/1/file/file_e2e_mine/1/file","metadata":{"fileId":"file_e2e_mine"}},
          {"id":"inv_e2e_wave","name":"E2E Wave","imageUrl":"https://api.vrchat.cloud/api/1/file/file_e2e_wave/1/file"},
          {"id":"inv_e2e_heart","name":"E2E Heart","imageUrl":"https://api.vrchat.cloud/api/1/file/file_e2e_heart/1/file"}
        ]}
        """);
// More discover shelves than one row of Explore Instances holds at a laptop's width, so the row
// scrolls sideways and shows its chevrons.
for (var i = 0; i < 14; i++) app.Vrchat.ContentShelf($"ip_e2e_shelf_{i}", $"E2E Shelf {i} With A Long Title", priority: i);
// A group the account owns with every permission, so its pop-up offers Edit Group, and VRChat's
// answer to a nameplate upload (POST groups/{id}/nameplate/image).
app.Vrchat.Group("grp_e2e_mine", "E2E Own Group", g => g.Set("ownerId", "usr_e2e_me").Set("myMember", new JsonObject
{
    ["userId"] = "usr_e2e_me", ["membershipStatus"] = "member", ["roleIds"] = new JsonArray(), ["permissions"] = new JsonArray("*"),
}));
app.Vrchat.Json("POST", "groups/grp_e2e_mine/nameplate/image",
    """{"nameplateAnchor":"anchored","nameplateId":"file_e2e_np","nameplateUrl":"https://api.vrchat.cloud/api/1/file/file_e2e_np/1/file"}""");
// A group the account is not in that takes join requests, and VRChat's answer to one.
app.Vrchat.Group("grp_e2e_ask", "E2E Ask Group", g => g.Set("joinState", "request").Set("description", "E2E ask to join"));
app.Vrchat.Json("POST", "groups/grp_e2e_ask/join", """{"groupId":"grp_e2e_ask","userId":"usr_e2e_me","membershipStatus":"requested"}""");
await app.LoginAsync();

var friends = new Dictionary<string, FakeUser>(StringComparer.Ordinal) { [alice.Id] = alice, [bob.Id] = bob, [carol.Id] = carol };

var builder = WebApplication.CreateSlimBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{controlPort}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var control = builder.Build();
control.MapGet("/health", () => Results.Ok(new { api = app.BaseAddress.ToString(), account = app.AccountId }));
control.MapPost("/friends/{id}/online", async (string id, string? location) =>
{
    if (!friends.TryGetValue(id, out var friend)) return Results.NotFound();
    await app.Pipeline.FriendOnlineAsync(friend, location ?? $"{world.Id}:2002~region(eu)", world);
    return Results.NoContent();
});
control.MapPost("/friends/{id}/offline", async (string id) =>
{
    if (!friends.TryGetValue(id, out var friend)) return Results.NotFound();
    await app.Pipeline.FriendOfflineAsync(friend);
    // Past the pending-offline delay, so the change lands now.
    app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
    await app.Jobs.SweepPendingPresenceAsync();
    return Results.NoContent();
});
control.MapPost("/notifications/friend-request", async (string from, string name) =>
{
    var sender = app.Vrchat.User(from, name);
    await app.Pipeline.NotificationAsync(app.Vrchat.Notification("friendRequest", sender));
    return Results.NoContent();
});
// Leave the shared friend list unchanged while giving the live log both kinds of row.
control.MapPost("/friend-log/{id}", async (string id) =>
{
    var friend = app.Vrchat.User($"usr_e2e_log_{id}", $"E2E Log {id}");
    app.Time.Advance(TimeSpan.FromSeconds(1));
    await app.Pipeline.FriendAddAsync(friend);
    app.Time.Advance(TimeSpan.FromSeconds(1));
    await app.Pipeline.FriendDeleteAsync(friend);
    return Results.NoContent();
});
control.MapPost("/pipeline", async (JsonObject frame) =>
{
    await app.Pipeline.SendRawAsync(frame.ToJsonString());
    return Results.NoContent();
});
// The account's PC with its agent, for the pages that act through it. None is connected until a
// test asks, as the other tests expect no PC. Its VRChat registry is a dictionary the test can
// seed and read, and the agent answers the registry reads and writes from it.
FakeDesktop? pc = null;
CancellationTokenSource? pcStop = null;
var registry = new ConcurrentDictionary<string, JsonNode?>(StringComparer.Ordinal);
// VRChat's config.json on that PC, as text; null while there is none.
string? vrchatConfig = null;
control.MapPost("/desktop/connect", async () =>
{
    if (pc is not null) return Results.Conflict();
    pc = await app.ConnectDesktopAsync("pc-e2e");
    pcStop = new CancellationTokenSource();
    _ = AnswerActionsAsync(pc, registry, () => vrchatConfig, pcStop.Token);
    return Results.NoContent();
});
control.MapPost("/desktop/game", async (bool running) =>
{
    if (pc is null) return Results.NotFound();
    await pc.GameRunningAsync(running);
    return Results.NoContent();
});
control.MapPost("/desktop/disconnect", async () =>
{
    if (pc is null) return Results.NoContent();
    await pcStop!.CancelAsync();
    await pc.DisposeAsync();
    pc = null;
    registry.Clear();
    vrchatConfig = null;
    return Results.NoContent();
});
// The game log of the connected PC: it enters an instance and these users join it, a minute apart,
// in the order given. Leaving is VRChat quitting.
control.MapPost("/desktop/instance", async (string location, string players) =>
{
    if (pc is null) return Results.NotFound();
    await pc.GameRunningAsync(true);
    var ids = players.Split(',');
    var start = app.Time.GetUtcNow().AddMinutes(-ids.Length - 1);
    var entries = new List<LogEntry> { GameLog.Location(location, "E2E Lobby").At(start) };
    for (var i = 0; i < ids.Length; i++)
    {
        var name = friends.TryGetValue(ids[i], out var friend) ? (string)friend.Json["displayName"]! : ids[i];
        entries.Add(GameLog.PlayerJoined(name, ids[i]).At(start.AddMinutes(i + 1)));
    }
    await pc.SendLogAsync([.. entries]);
    return Results.NoContent();
});
control.MapPost("/desktop/instance/leave", async () =>
{
    if (pc is null) return Results.NotFound();
    await pc.SendLogAsync(GameLog.Quit());
    await pc.GameRunningAsync(false);
    return Results.NoContent();
});
control.MapPut("/desktop/config", async (HttpRequest request) =>
{
    using var reader = new StreamReader(request.Body);
    vrchatConfig = await reader.ReadToEndAsync();
    return Results.NoContent();
});
control.MapGet("/desktop/registry", () => Results.Ok(registry));
control.MapPut("/desktop/registry/{key}", (string key, JsonNode? value) =>
{
    registry[key] = value;
    return Results.NoContent();
});
// What the legacy import's review needs: a status change this server recorded that the uploaded file
// remembers differently, and the descriptions it holds now (to see nothing changed before the import).
control.MapPost("/legacy/seed-status", async () =>
{
    await using var db = app.CreateDbContext();
    db.UserStatusChanges.AddRange(
        new VRCX.Common.VrcxDb.UserStatusChange
        {
            UserId = "usr_e2e_alice", ChangedAt = new DateTimeOffset(2026, 11, 1, 10, 0, 0, TimeSpan.Zero),
            Status = "busy", StatusDescription = "on the server", PreviousStatus = "active", PreviousStatusDescription = "server before",
        },
        new VRCX.Common.VrcxDb.UserStatusChange
        {
            UserId = "usr_e2e_bob", ChangedAt = new DateTimeOffset(2026, 11, 1, 11, 0, 0, TimeSpan.Zero),
            Status = "active", StatusDescription = "same", PreviousStatus = "busy", PreviousStatusDescription = "",
        });
    await db.SaveChangesAsync();
    return Results.NoContent();
});
control.MapGet("/legacy/status-descriptions", async () =>
{
    await using var db = app.CreateDbContext();
    var rows = await db.Database.SqlQueryRaw<string>("SELECT coalesce(status_description, '') AS \"Value\" FROM user_status_changes ORDER BY id").ToListAsync();
    return Results.Ok(rows);
});
await control.StartAsync();

Console.WriteLine($"VRCX_E2E_READY {app.BaseAddress} account={app.AccountId} control=http://127.0.0.1:{controlPort}");
var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.TrySetResult(); };
AppDomain.CurrentDomain.ProcessExit += (_, _) => stop.TrySetResult();
await stop.Task;
await control.StopAsync();

// The agent's side of the registry actions, as agent/ answers them: a read hands back the value
// ({"value": ...}, null when VRChat has none), a write keeps it. Anything else is done and answered.
static async Task AnswerActionsAsync(FakeDesktop pc, ConcurrentDictionary<string, JsonNode?> registry, Func<string?> config, CancellationToken stop)
{
    while (!stop.IsCancellationRequested)
    {
        ClientAction action;
        try { action = await pc.NextActionAsync(TimeSpan.FromSeconds(5)); }
        catch (TimeoutException) { continue; }
        catch (InvalidOperationException) { return; }
        if (string.IsNullOrEmpty(action.RequestId)) continue;
        var json = "";
        switch (action.ActionCase)
        {
            case ClientAction.ActionOneofCase.ReadVrchatRegistryKey:
                registry.TryGetValue(action.ReadVrchatRegistryKey.Key, out var value);
                json = new JsonObject { ["value"] = value?.DeepClone() }.ToJsonString();
                break;
            case ClientAction.ActionOneofCase.ReadVrchatConfig:
                json = new JsonObject { ["exists"] = config() is not null, ["json"] = config() ?? "" }.ToJsonString();
                break;
            case ClientAction.ActionOneofCase.SetVrchatRegistryKey:
                registry[action.SetVrchatRegistryKey.Key] = JsonNode.Parse(action.SetVrchatRegistryKey.ValueJson);
                break;
        }
        try { await pc.CompleteAsync(action, json: json); }
        catch (Exception ex) when (ex is System.Net.WebSockets.WebSocketException or ObjectDisposedException) { return; }
    }
}
