using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// The avatar controls a PC reports pass through this server and are never stored: a page sees them
// while they are true, and what it changes reaches that PC, game and avatar once or not at all.
public sealed class VoiceControlsTests
{
    private const string Pc = "pc-controls";
    private const string Room = "wrld_controls:1~region(eu)";
    private const string Log = "output_log_2026-01-01_10-00-00.txt";
    private const string Worn = "avtr_00000000-0000-0000-0000-000000000001";
    private const string Other = "avtr_00000000-0000-0000-0000-000000000002";

    private static readonly object[] Controls =
    [
        new { key = "Jacket/Sleeves", label = "sleeves", menu = "Clothes", kind = "bool", aliases = new[] { "arms" }, value = true, inverted = true },
        new { key = "Hair", label = "hair", menu = (string?)null, kind = "int", aliases = Array.Empty<string>(), value = 3, inverted = (bool?)null },
        new { key = "Glow", label = "glow", menu = (string?)null, kind = "float", aliases = Array.Empty<string>(), value = 0.5, inverted = (bool?)null },
    ];

    private static async Task<FakeDesktop> PlayAsync(VrcxScenario app)
    {
        var pc = await app.ConnectDesktopAsync(Pc);
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").InFile(Log), GameLog.Location(Room, "Controls").InFile(Log));
        return pc;
    }

    private static async Task<string> SessionAsync(VrcxScenario app) => (await app.GetJsonAsync($"/1/voice/{Pc}/context")).GetProperty("session").GetString()!;

    private static Task<HttpResponseMessage> PostReportAsync(VrcxScenario app, string session, string avatarId = Worn, string? accountId = null, object[]? controls = null) =>
        app.Api.PostAsJsonAsync($"/1/voice/{Pc}/controls", new
        {
            accountId = accountId ?? app.AccountId, session, avatarId, controls = controls ?? Controls,
            diagnostics = new[] { new { at = "2026-01-01T10:00:00Z", stage = "match", message = "heard sleeves" } },
        });

    /// <summary>Reports and gives back the command, whose value kind is Null when none waits.</summary>
    private static async Task<JsonElement> ReportAsync(VrcxScenario app, string session, string avatarId = Worn)
    {
        using var response = await PostReportAsync(app, session, avatarId);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("command");
    }

    private static Task<JsonElement> ReadAsync(VrcxScenario app) => app.GetJsonAsync(app.AccountPath("voice-controls"));

    private static async Task AssertEmptyAsync(VrcxScenario app)
    {
        var read = await ReadAsync(app);
        await Assert.That(read.TryGetProperty("avatarId", out _)).IsFalse();
        await Assert.That(read.GetProperty("controls").GetArrayLength()).IsEqualTo(0);
        await Assert.That(read.GetProperty("diagnostics").GetArrayLength()).IsEqualTo(0);
    }

    private static async Task SetAsync(VrcxScenario app, object values, string? problem = null, HttpStatusCode status = HttpStatusCode.Conflict)
    {
        // Serialized apart, as the web defaults of PostAsJsonAsync would lower the case of the parameters' names.
        using var response = await app.Api.PostAsJsonAsync(app.AccountPath("voice-controls"), new { avatarId = Worn, values = JsonSerializer.SerializeToElement(values) });
        await Assert.That(response.StatusCode).IsEqualTo(problem is null ? HttpStatusCode.NoContent : status);
        if (problem is not null) await AssertProblemAsync(response, problem);
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, string type) =>
        await Assert.That((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo(type);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_page_sees_the_live_controls_and_its_change_is_handed_out_once(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await AssertEmptyAsync(app);
        await SetAsync(app, new { Hair = 1 }, "Voice.NoControls");
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);

        await Assert.That((await ReportAsync(app, session)).ValueKind).IsEqualTo(JsonValueKind.Null);
        var read = await ReadAsync(app);
        await Assert.That(read.GetProperty("avatarId").GetString()).IsEqualTo(Worn);
        await Assert.That(read.GetProperty("controls")[0].GetRawText())
            .IsEqualTo("""{"key":"Jacket/Sleeves","label":"sleeves","menu":"Clothes","kind":"bool","aliases":["arms"],"value":true,"inverted":true}""");
        await Assert.That(read.GetProperty("diagnostics")[0].GetProperty("message").GetString()).IsEqualTo("heard sleeves");

        // Two quick changes both count, and the later one of the same control wins.
        await SetAsync(app, new Dictionary<string, object> { ["Jacket/Sleeves"] = false, ["Hair"] = 1 });
        await SetAsync(app, new { Hair = 2, Glow = -1 });
        var command = await ReportAsync(app, session);
        await Assert.That(command.GetProperty("avatarId").GetString()).IsEqualTo(Worn);
        var values = command.GetProperty("values");
        await Assert.That(values.GetProperty("Jacket/Sleeves").GetBoolean()).IsFalse();
        await Assert.That(values.GetProperty("Hair").GetInt32()).IsEqualTo(2);
        await Assert.That(values.GetProperty("Glow").GetInt32()).IsEqualTo(-1);
        await Assert.That((await ReportAsync(app, session)).ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Controls_and_changes_expire()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);
        await ReportAsync(app, session);

        await SetAsync(app, new { Hair = 1 });
        app.Time.Advance(TimeSpan.FromSeconds(6));
        await Assert.That((await ReadAsync(app)).GetProperty("controls").GetArrayLength()).IsEqualTo(3);
        await Assert.That((await ReportAsync(app, session)).ValueKind).IsEqualTo(JsonValueKind.Null);

        app.Time.Advance(TimeSpan.FromSeconds(11));
        await AssertEmptyAsync(app);
        await SetAsync(app, new { Hair = 1 }, "Voice.NoControls");
    }

    [Test]
    public async Task The_agent_is_told_whether_a_page_has_the_controls_open()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { EnableMcp = true });
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        await using var mcp = await app.ConnectMcpAsync();
        var session = await SessionAsync(app);
        async Task<bool> ActiveAsync()
        {
            using var response = await PostReportAsync(app, session);
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("active").GetBoolean();
        }

        await Assert.That(await ActiveAsync()).IsFalse();
        await McpTests.CallAsync(mcp, "get_avatar_controls");
        await Assert.That(await ActiveAsync()).IsFalse();

        await ReadAsync(app);
        await Assert.That(await ActiveAsync()).IsTrue();
        app.Time.Advance(TimeSpan.FromSeconds(16));
        await Assert.That(await ActiveAsync()).IsFalse();
        await SetAsync(app, new { Hair = 1 });
        await Assert.That(await ActiveAsync()).IsTrue();
    }

    [Test]
    public async Task A_change_does_not_follow_to_another_avatar_or_stay()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);
        await ReportAsync(app, session);

        await SetAsync(app, new { Hair = 1 });
        await Assert.That((await ReportAsync(app, session, Other)).ValueKind).IsEqualTo(JsonValueKind.Null);
        await SetAsync(app, new { Hair = 1 }, "Voice.AvatarChanged");
        // Back in the first avatar, what waited for it is gone.
        await Assert.That((await ReportAsync(app, session)).ValueKind).IsEqualTo(JsonValueKind.Null);

        await SetAsync(app, new { Hair = 1 });
        await pc.SendLogAsync(GameLog.Location("wrld_controls:2~region(eu)", "Controls").InFile(Log));
        await AssertEmptyAsync(app);
        await SetAsync(app, new { Hair = 1 }, "Voice.NoControls");
        using (var stale = await PostReportAsync(app, session)) await AssertProblemAsync(stale, "Voice.StaleSession");
        var next = await SessionAsync(app);
        await Assert.That((await ReportAsync(app, next)).ValueKind).IsEqualTo(JsonValueKind.Null);

        await pc.GameRunningAsync(false);
        await AssertEmptyAsync(app);
        using var closed = await PostReportAsync(app, next);
        await AssertProblemAsync(closed, "Voice.NoContext");
    }

    [Test]
    public async Task Malformed_reports_and_changes_are_refused()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);
        object Control(string key = "A", string kind = "bool", object? value = null) => new { key, label = "a", kind, aliases = Array.Empty<string>(), value = value ?? true };
        foreach (var bad in new object[][] { [Control(), Control()], [Control(key: "a//b")], [Control(kind: "int")], [Control(kind: "string", value: "x")], [new { key = "A", label = "a", kind = "bool" }] })
        {
            using var refused = await PostReportAsync(app, session, controls: bad);
            await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
        using (var stranger = await PostReportAsync(app, session, accountId: "usr_stranger")) await AssertProblemAsync(stranger, "Voice.StaleSession");
        await AssertEmptyAsync(app);

        await ReportAsync(app, session);
        foreach (var bad in new object[] { new { }, new { Missing = true }, new { Hair = true }, new { Hair = 256 }, new { Hair = 1.5 }, new { Glow = 1.1 }, new { Glow = "1" } })
            await SetAsync(app, bad, "Voice.InvalidCommand", HttpStatusCode.BadRequest);
        await Assert.That((await ReportAsync(app, session)).ValueKind).IsEqualTo(JsonValueKind.Null);

        using var anonymous = app.CreateClient(authenticated: false);
        await Assert.That((await anonymous.GetAsync(app.AccountPath("voice-controls"))).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await anonymous.PostAsJsonAsync($"/1/voice/{Pc}/controls", new { })).StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task An_assistant_reads_the_same_controls_without_ids_addresses_or_diagnostics()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { EnableMcp = true });
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        using var created = await app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "Hermes", expiresInDays = 7 });
        await using var mcp = await app.ConnectMcpAsync((await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("secret").GetString()!);
        app.Vrchat.ClearRequests();

        var none = await McpTests.CallAsync(mcp, "get_avatar_controls");
        await Assert.That(none.GetProperty("controls").GetProperty("total").GetInt32()).IsEqualTo(0);
        await Assert.That(none.GetProperty("caveats").GetArrayLength()).IsEqualTo(1);

        await ReportAsync(app, await SessionAsync(app));
        var answer = await McpTests.CallAsync(mcp, "get_avatar_controls", new() { ["limit"] = 2 });

        var page = answer.GetProperty("controls");
        await Assert.That(page.GetProperty("total").GetInt32()).IsEqualTo(3);
        await Assert.That(page.GetProperty("nextOffset").GetInt32()).IsEqualTo(2);
        var first = page.GetProperty("items")[0];
        // The name is the label the agent reported.
        await Assert.That(first.GetProperty("name").GetString()).IsEqualTo("sleeves");
        await Assert.That(first.GetProperty("aliases")[0].GetString()).IsEqualTo("arms");
        await Assert.That(first.GetProperty("kind").GetString()).IsEqualTo("bool");
        await Assert.That(first.GetProperty("value").GetBoolean()).IsTrue();
        foreach (var left in new[] { "heard sleeves", Worn, "avatarId", "Jacket/Sleeves", "\"key\"" })
            await Assert.That(answer.GetRawText()).DoesNotContain(left);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }
}
