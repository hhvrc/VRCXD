using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Presence;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// A spoken command acts on the one game of the PC it was spoken at, or on nothing.
public sealed class VoiceTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_second_pc_can_read_shortcuts_but_cannot_overwrite_a_newer_profile(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        var url = app.AccountPath("voice-profile");
        var settings = await app.GetJsonAsync(app.AccountPath("settings"));
        var profile = new { revision = 0, avatars = new { ember = "avtr_00000000-0000-0000-0000-000000000001" }, presets = new { }, phrases = new { comfy = "wear ember" } };
        await Assert.That((await app.GetJsonAsync(url)).GetProperty("revision").GetInt32()).IsEqualTo(0);
        await Assert.That((await app.Api.PostAsJsonAsync(url, profile)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await app.Api.PostAsJsonAsync(url, profile)).StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await app.Api.PutAsJsonAsync(app.AccountPath("settings"), settings)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        var saved = await app.GetJsonAsync(url);
        await Assert.That(saved.GetProperty("revision").GetInt32()).IsEqualTo(1);
        await Assert.That(saved.GetProperty("phrases").GetProperty("comfy").GetString()).IsEqualTo("wear ember");
        var modern = url + "?includeMatches=true";
        var learned = await app.GetJsonAsync(modern);
        await Assert.That(learned.GetProperty("matches").GetArrayLength()).IsEqualTo(0);
        var item = new { phrase = "sleeves", avatarId = profile.avatars.ember, parameter = "Jacket/Sleeves", confirmations = 2 };
        var update = new { revision = 1, profile.avatars, profile.presets, profile.phrases, matches = new[] { item } };
        await Assert.That((await app.Api.PostAsJsonAsync(url, update with { matches = new[] { item, item } })).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await app.Api.PostAsJsonAsync(url, update)).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await app.GetJsonAsync(url)).TryGetProperty("matches", out _)).IsFalse();
        await Assert.That((await app.Api.PostAsJsonAsync(url, profile with { revision = 2 })).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await app.GetJsonAsync(modern)).GetProperty("matches")[0].GetProperty("parameter").GetString()).IsEqualTo(item.parameter);
        await Assert.That((await app.Api.PostAsJsonAsync(url, update with { revision = 3, matches = [] })).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await app.GetJsonAsync(modern)).GetProperty("matches").GetArrayLength()).IsEqualTo(0);
        var bad = new { revision = 4, avatars = new { }, presets = new { }, phrases = new { }, enabled = true };
        await Assert.That((await app.Api.PostAsJsonAsync(url, bad)).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Control_edits_are_kept_from_older_agents_and_survive_their_saves()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var url = app.AccountPath("voice-profile");
        var modern = url + "?includeMatches=true&includeControls=true";
        const string avatar = "avtr_00000000-0000-0000-0000-000000000001";
        object Profile(int revision, params object[] controls) => new { revision, avatars = new { }, presets = new { }, phrases = new { }, controls };
        object Edit(string key = "Jacket/Sleeves", string id = avatar, string[]? aliases = null, string[]? links = null) =>
            new { avatarId = id, key, aliases = aliases ?? ["sleeves"], inverted = (bool?)null, links = links ?? ["Jacket/Cuffs"] };

        await Assert.That((await app.GetJsonAsync(modern)).GetProperty("controls").GetArrayLength()).IsEqualTo(0);
        foreach (var bad in new[]
        {
            Profile(0, Edit(), Edit()), Profile(0, Edit(key: "a//b")), Profile(0, Edit(key: "a*")), Profile(0, Edit(id: "avtr_x")),
            Profile(0, Edit(aliases: ["On", "on"])), Profile(0, Edit(aliases: [" "])), Profile(0, Edit(links: ["Jacket/Sleeves"])), Profile(0, Edit(links: ["a?"])),
        })
        {
            using var refused = await app.Api.PostAsJsonAsync(url, bad);
            await AssertProblemAsync(refused, HttpStatusCode.BadRequest, "Voice.InvalidCommand");
        }

        await Assert.That((await app.Api.PostAsJsonAsync(url, Profile(0, Edit()))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        // An agent from before the control edits asks for the matches alone.
        foreach (var older in new[] { url, url + "?includeMatches=true" })
            await Assert.That((await app.GetJsonAsync(older)).TryGetProperty("controls", out _)).IsFalse();
        await Assert.That((await app.GetJsonAsync(url + "?includeControls=true")).TryGetProperty("matches", out _)).IsFalse();
        using (var old = await app.Api.PostAsJsonAsync(url, new { revision = 1, avatars = new { }, presets = new { }, phrases = new { } }))
        {
            await Assert.That(old.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That((await old.Content.ReadFromJsonAsync<JsonElement>()).TryGetProperty("controls", out _)).IsFalse();
        }
        var kept = (await app.GetJsonAsync(modern)).GetProperty("controls")[0];
        await Assert.That(kept.GetRawText()).IsEqualTo($$"""{"avatarId":"{{avatar}}","key":"Jacket/Sleeves","aliases":["sleeves"],"inverted":null,"links":["Jacket/Cuffs"]}""");

        await Assert.That((await app.Api.PostAsJsonAsync(url, Profile(2))).StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await app.GetJsonAsync(modern)).GetProperty("controls").GetArrayLength()).IsEqualTo(0);
    }

    private const string Pc = "pc-voice";
    private const string Room = "wrld_voice:1~region(eu)";
    private const string AdultRoom = "wrld_voice:2~group(grp_voice)~groupAccessType(plus)~ageGate~region(eu)";
    private const string FirstLog = "output_log_2026-01-01_10-00-00.txt";
    private const string SecondLog = "output_log_2026-01-01_11-00-00.txt";

    private static async Task<FakeDesktop> PlayAsync(VrcxScenario app, string room = Room, string clientId = Pc)
    {
        var pc = await app.ConnectDesktopAsync(clientId);
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").InFile(FirstLog), GameLog.Location(room, "Voice").InFile(FirstLog));
        return pc;
    }

    private static Task<JsonElement> ContextAsync(VrcxScenario app) => app.GetJsonAsync($"/1/voice/{Pc}/context");

    private static async Task<string> SessionAsync(VrcxScenario app) => (await ContextAsync(app)).GetProperty("session").GetString()!;

    private static async Task AssertNoContextAsync(VrcxScenario app)
    {
        using var response = await app.Api.GetAsync($"/1/voice/{Pc}/context");
        await AssertProblemAsync(response, HttpStatusCode.Conflict, "Voice.NoContext");
    }

    private static Task<HttpResponseMessage> SendAsync(VrcxScenario app, string session, string action, string? avatarId = null, Guid? commandId = null, string? accountId = null) =>
        app.Api.PostAsJsonAsync($"/1/voice/{Pc}/command", new { accountId = accountId ?? app.AccountId, session, commandId = commandId ?? Guid.NewGuid(), action, avatarId });

    private static async Task<string> SayAsync(VrcxScenario app, string action, string? avatarId = null)
    {
        using var response = await SendAsync(app, await SessionAsync(app), action, avatarId);
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("message").GetString()!;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string type)
    {
        await Assert.That(response.StatusCode).IsEqualTo(status);
        await Assert.That((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo(type);
    }

    private static async Task SetSafeAvatarAsync(VrcxScenario app, string avatarId)
    {
        await using var db = app.CreateDbContext();
        var account = await db.Accounts.SingleAsync(a => a.UserId == app.AccountId);
        account.Settings = account.Settings with { SafeAvatarId = avatarId };
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task The_context_names_the_account_and_its_avatars()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);

        var open = await ContextAsync(app);
        await SetSafeAvatarAsync(app, "avtr_safe");
        var guarded = await ContextAsync(app);

        await Assert.That(open.GetProperty("accountId").GetString()).IsEqualTo(app.AccountId);
        await Assert.That(open.GetProperty("safeAvatarId").ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(open.GetProperty("restricted").GetBoolean()).IsFalse();
        await using (var db = app.CreateDbContext())
            await Assert.That(open.GetProperty("avatarId").GetString()).IsEqualTo((await db.Accounts.SingleAsync(a => a.UserId == app.AccountId)).CurrentAvatarId);
        await Assert.That(guarded.GetProperty("safeAvatarId").GetString()).IsEqualTo("avtr_safe");
        await Assert.That(guarded.GetProperty("restricted").GetBoolean()).IsTrue();
        await Assert.That(guarded.GetProperty("session").GetString()).IsEqualTo(open.GetProperty("session").GetString());
    }

    [Test]
    public async Task There_is_no_context_without_a_connected_running_game_in_a_room()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await AssertNoContextAsync(app);

        // A PC of the account that plays is not a stand-in for the one that was asked about.
        await using var other = await PlayAsync(app, clientId: "pc-other");
        await AssertNoContextAsync(app);
        await other.GameRunningAsync(false);

        await using var pc = await app.ConnectDesktopAsync(Pc);
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").InFile(FirstLog));
        await AssertNoContextAsync(app);

        await pc.SendLogAsync(GameLog.Location(Room, "Voice").InFile(FirstLog));
        await ContextAsync(app);

        await pc.GameRunningAsync(false);
        await AssertNoContextAsync(app);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_second_game_on_the_PC_leaves_no_context(bool sameAccount)
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        await ContextAsync(app);

        await pc.SendLogAsync(
            GameLog.UserAuthenticated(sameAccount ? app.AccountId! : "usr_voice_second", "Second").InFile(SecondLog),
            GameLog.Location("wrld_voice:9", "Voice").InFile(SecondLog));

        await AssertNoContextAsync(app);
    }

    [Test]
    public async Task The_account_playing_on_another_PC_too_leaves_no_context()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        await ContextAsync(app);

        await using var other = await PlayAsync(app, AdultRoom, "pc-other");

        await AssertNoContextAsync(app);
    }

    [Test]
    public async Task A_game_of_an_account_this_server_does_not_have_leaves_no_context()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync(Pc);
        await pc.GameRunningAsync(true);

        await pc.SendLogAsync(GameLog.UserAuthenticated("usr_voice_stranger", "Stranger").InFile(FirstLog), GameLog.Location(Room, "Voice").InFile(FirstLog));

        await AssertNoContextAsync(app);
    }

    [Test]
    public async Task A_session_ends_with_the_room_the_game_and_the_connection()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var sessions = new List<string>();
        async Task NextAsync()
        {
            var session = await SessionAsync(app);
            await Assert.That(sessions).DoesNotContain(session);
            foreach (var old in sessions)
            {
                using var response = await SendAsync(app, old, "dndOn");
                await AssertProblemAsync(response, HttpStatusCode.Conflict, "Voice.StaleSession");
            }
            sessions.Add(session);
        }

        await using (var pc = await PlayAsync(app))
        {
            await NextAsync();
            await pc.SendLogAsync(GameLog.Location(AdultRoom, "Voice").InFile(FirstLog));
            await NextAsync();
            // The first room again is another stay.
            await pc.SendLogAsync(GameLog.Location(Room, "Voice").InFile(FirstLog));
            await NextAsync();
            await pc.GameRunningAsync(false);
            await pc.GameRunningAsync(true);
            await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").InFile(SecondLog), GameLog.Location(Room, "Voice").InFile(SecondLog));
            await NextAsync();
        }

        await using var again = await app.ConnectDesktopAsync(Pc);
        await again.GameRunningAsync(true);
        // The log goes on where it was, so only the connection is new.
        await NextAsync();
    }

    [Test]
    public async Task A_command_for_another_account_is_refused()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);

        using var response = await SendAsync(app, await SessionAsync(app), "dndOn", accountId: "usr_voice_second");

        await AssertProblemAsync(response, HttpStatusCode.Conflict, "Voice.StaleSession");
    }

    [Test]
    public async Task A_wear_waits_for_the_pipeline_writer_without_holding_the_lock_during_the_put()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);
        var locks = app.Services.GetRequiredService<PresenceLocks>();
        Task<HttpResponseMessage> request;
        using (await locks.AcquireAsync([app.AccountId!], CancellationToken.None))
        {
            request = SendAsync(app, session, "wear", "avtr_race");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (app.Vrchat.CountOf("PUT", "avatars/avtr_race/select") == 0)
                await Task.Delay(10, timeout.Token);
            await Task.WhenAny(request, Task.Delay(150));
            await Assert.That(request.IsCompleted).IsFalse();
        }
        using var result = await request;
        await Assert.That(result.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.AvatarUsages.CountAsync(u => u.OwnerUserId == app.AccountId && u.AvatarId == "avtr_race")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("PUT", "avatars/avtr_race/select")).IsEqualTo(1);
    }

    [Test]
    public async Task A_command_id_acts_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);
        var id = Guid.NewGuid();
        app.Vrchat.ClearRequests();

        var answers = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => SendAsync(app, session, "wear", "avtr_twice", id)));

        await Assert.That(answers.Count(a => a.StatusCode == HttpStatusCode.OK)).IsEqualTo(1);
        foreach (var refused in answers.Where(a => a.StatusCode != HttpStatusCode.OK))
            await AssertProblemAsync(refused, HttpStatusCode.Conflict, "Voice.DuplicateCommand");
        await Assert.That(app.Vrchat.CountOf("PUT", "avatars/avtr_twice/select")).IsEqualTo(1);
        foreach (var answer in answers) answer.Dispose();
    }

    [Test]
    public async Task Only_the_listed_actions_with_what_they_need_are_taken()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        var session = await SessionAsync(app);
        app.Vrchat.ClearRequests();

        using var unknown = await SendAsync(app, session, "launch");
        using var nothingToWear = await SendAsync(app, session, "wear");
        using var notAnAvatar = await SendAsync(app, session, "wear", "usr_voice_second");
        using var noId = await SendAsync(app, session, "dndOn", commandId: Guid.Empty);

        await AssertProblemAsync(unknown, HttpStatusCode.BadRequest, "Voice.UnknownAction");
        await AssertProblemAsync(nothingToWear, HttpStatusCode.BadRequest, "Voice.InvalidCommand");
        await AssertProblemAsync(notAnAvatar, HttpStatusCode.BadRequest, "Voice.InvalidCommand");
        await AssertProblemAsync(noId, HttpStatusCode.BadRequest, "Voice.InvalidCommand");
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task Only_the_safe_avatar_is_worn_where_the_room_is_not_age_gated()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await SetSafeAvatarAsync(app, "avtr_safe");
        await using var pc = await PlayAsync(app);

        using (var refused = await SendAsync(app, await SessionAsync(app), "wear", "avtr_other"))
            await AssertProblemAsync(refused, HttpStatusCode.Forbidden, "Voice.AvatarRestricted");
        app.Vrchat.AssertNotCalled("PUT", "avatars/avtr_other/select");
        await SayAsync(app, "wear", "avtr_safe");
        app.Vrchat.AssertCalled("PUT", "avatars/avtr_safe/select");

        await pc.SendLogAsync(GameLog.Location(AdultRoom, "Voice").InFile(FirstLog));
        await Assert.That((await ContextAsync(app)).GetProperty("restricted").GetBoolean()).IsFalse();
        await SayAsync(app, "wear", "avtr_other");
        app.Vrchat.AssertCalled("PUT", "avatars/avtr_other/select");
    }

    [Test]
    public async Task A_room_VRChat_called_age_gated_is_not_restricted()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await SetSafeAvatarAsync(app, "avtr_safe");
        await using var pc = await PlayAsync(app);
        await Assert.That((await ContextAsync(app)).GetProperty("restricted").GetBoolean()).IsTrue();

        await using (var db = app.CreateDbContext())
            await db.Instances.Where(i => i.Location == Room).ExecuteUpdateAsync(set => set.SetProperty(i => i.AgeGate, true));

        await Assert.That((await ContextAsync(app)).GetProperty("restricted").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Who_joined_names_the_last_to_join_this_room_newest_first()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app, AdultRoom);
        await pc.SendLogAsync(GameLog.PlayerJoined("Elsewhere", "usr_voice_elsewhere").InFile(FirstLog));
        await pc.SendLogAsync(GameLog.Location(Room, "Voice").InFile(FirstLog));
        await Assert.That(await SayAsync(app, "whoJoined")).IsEqualTo("Nobody else has joined.");

        await pc.SendLogAsync([.. Enumerable.Range(1, 6).Select(i => GameLog.PlayerJoined($"Guest {i}", $"usr_voice_{i}").InFile(FirstLog))]);

        await Assert.That(await SayAsync(app, "whoJoined")).IsEqualTo("Last to join: Guest 6, Guest 5, Guest 4, Guest 3, Guest 2.");
    }

    [Test]
    public async Task Do_not_disturb_is_VRCXDs_own()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await PlayAsync(app);
        app.Vrchat.ClearRequests();
        async Task<bool> OnAsync() => (await app.GetJsonAsync(app.AccountPath("notification-settings"))).GetProperty("doNotDisturb").GetBoolean();

        await SayAsync(app, "dndOn");
        await Assert.That(await OnAsync()).IsTrue();
        await SayAsync(app, "dndOff");
        await Assert.That(await OnAsync()).IsFalse();

        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }
}
