using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The Tools page's writes, checked against the fake VRChat: what the server sends has to be
// the same call the original app made.
public sealed class ToolsTests
{
    private static async Task<HttpClient> LoginAsync(VrcxScenario app)
    {
        app.Vrchat
            .Json("auth/user", """{"id":"usr_tools","displayName":"Tools","username":"tools","status":"active","tags":[],"onlineFriends":[],"activeFriends":[],"friendGroupNames":[]}""")
            .Json("auth/user/friends?offline=false&n=100&offset=0", """[{"id":"usr_f","displayName":"Friend","location":"offline","tags":[],"bio":"dc: friend#1","currentAvatarImageUrl":"https://img/full"}]""")
            .Json("auth/user/friends?offline=true&n=100&offset=0", "[]")
            .Json("users/usr_tools/groups", "[]")
            .Json("favorite/groups?n=100", "[]")
            .Json("favorites?n=100&offset=0", "[]")
            .Json("auth/user/playermoderations", "[]")
            .Json("userNotes?n=100&offset=0", "[]")
            .Json("auth/user/notifications?n=100&offset=0", "[]")
            .Json("notifications?n=100&offset=0", "[]")
            .Json("logout", "{}");
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "tools", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var sync = await client.PostAsync("/1/accounts/usr_tools/sync", null);
        await Assert.That(sync.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        return client;
    }

    [Test]
    public async Task Group_actions_make_the_originals_calls()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("users/usr_tools/groups/invited", """[{"id":"gmem_1","groupId":"grp_1","name":"One","shortCode":"ONE","discriminator":"1234","memberCount":5}]""")
            .Json("groups/grp_1/join", """{"membershipStatus":"requested"}""")
            .Json("groups/grp_1/block", "{}")
            .Json("groups/grp_1/requests", "{}")
            .Json("groups/grp_1/members/usr_tools", "{}");
        using var client = await LoginAsync(app);
        const string groups = "/1/accounts/usr_tools/groups";

        var invited = await client.GetFromJsonAsync<JsonElement>($"{groups}/invited");
        await Assert.That(invited[0].GetProperty("groupId").GetString()).IsEqualTo("grp_1");
        await Assert.That(invited[0].GetProperty("memberCount").GetInt32()).IsEqualTo(5);

        var joined = await (await client.PostAsync($"{groups}/grp_1/join", null)).Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(joined.GetProperty("membershipStatus").GetString()).IsEqualTo("requested");
        await Assert.That((await client.PostAsync($"{groups}/grp_1/block", null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await client.DeleteAsync($"{groups}/grp_1/request")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await client.DeleteAsync($"{groups}/grp_1/membership")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        await Assert.That(app.Vrchat.Calls).Contains("POST groups/grp_1/join");
        await Assert.That(app.Vrchat.Calls).Contains("POST groups/grp_1/block");
        await Assert.That(app.Vrchat.Calls).Contains("DELETE groups/grp_1/requests");
        await Assert.That(app.Vrchat.Calls).Contains("DELETE groups/grp_1/members/usr_tools");
    }

    [Test]
    public async Task Other_group_states_are_refused_by_the_route()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await LoginAsync(app);
        var response = await client.GetAsync("/1/accounts/usr_tools/groups/members");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Editing_an_invite_message_returns_every_slot()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("message/usr_tools/requestResponse/3", """[{"id":"m0","slot":0,"message":"a","messageType":"requestResponse"},{"id":"m3","slot":3,"message":"new","messageType":"requestResponse","updatedAt":"2026-11-01T10:00:00Z"}]""");
        using var client = await LoginAsync(app);

        var response = await client.PutAsJsonAsync("/1/accounts/usr_tools/invite-messages/requestResponse/3", new { message = "new" });
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var slots = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(slots.GetArrayLength()).IsEqualTo(2);
        await Assert.That(slots[1].GetProperty("message").GetString()).IsEqualTo("new");
        await Assert.That(app.Vrchat.Calls).Contains("PUT message/usr_tools/requestResponse/3");

        var tooLong = await client.PutAsJsonAsync("/1/accounts/usr_tools/invite-messages/message/0", new { message = new string('x', 65) });
        await Assert.That(tooLong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Saving_a_note_updates_what_the_export_reads()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("userNotes", """{"id":"unt_1","userId":"usr_tools","targetUserId":"usr_f","note":"hello"}""");
        using var client = await LoginAsync(app);

        var before = await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_tools/tools/friends");
        var row = before.EnumerateArray().Single(f => f.GetProperty("userId").GetString() == "usr_f");
        await Assert.That(row.GetProperty("bio").GetString()).IsEqualTo("dc: friend#1");
        // VRChat sends friends without a thumbnail: the full image stands in, as in the original.
        await Assert.That(row.GetProperty("thumbnailImageUrl").GetString()).IsEqualTo("https://img/full");

        var saved = await client.PutAsJsonAsync("/1/accounts/usr_tools/user-notes/usr_f", new { note = "hello" });
        await Assert.That(saved.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Calls).Contains("POST userNotes");

        var after = await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_tools/tools/friends");
        row = after.EnumerateArray().Single(f => f.GetProperty("userId").GetString() == "usr_f");
        await Assert.That(row.GetProperty("note").GetString()).IsEqualTo("hello");
    }

    [Test]
    public async Task Report_labels_come_from_the_config()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("config", """{"reportOptions":{"user":{},"world":{}},"reportCategories":{"bio":{"text":"Biography","title":"x"}},"reportReasons":{"spam":{"text":"Spam"}}}""");
        using var client = await LoginAsync(app);

        var options = await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_tools/moderation-reports/options");
        await Assert.That(options.GetProperty("types").GetArrayLength()).IsEqualTo(2);
        await Assert.That(options.GetProperty("categories").GetProperty("bio").GetString()).IsEqualTo("Biography");
        await Assert.That(options.GetProperty("reasons").GetProperty("spam").GetString()).IsEqualTo("Spam");
    }

    // Users wanted to mark an event as one they will attend, or take it into their own calendar.
    [Test, Regressions.Issue(1472)]
    public async Task Issue_1472_the_calendar_lists_events_follows_one_and_exports_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("calendar", """{"results":[{"id":"cal_1","ownerId":"grp_c","title":"Party","startsAt":"2026-11-01T20:00:00Z","endsAt":"2026-11-01T21:00:00Z","userInterest":{"isFollowing":false}},{"id":"cal_2","ownerId":"grp_gone","title":"Gone"}],"hasNext":false}""")
            .Status("groups/grp_gone?includeRoles=true", HttpStatusCode.NotFound)
            .Json("groups/grp_c?includeRoles=true", """{"id":"grp_c","name":"Club","shortCode":"CLUB","discriminator":"0001","bannerUrl":"https://img/banner"}""")
            .Json("groups/grp_c/roles", "[]")
            .Json("calendar/grp_c/cal_1/follow", """{"id":"cal_1","ownerId":"grp_c","title":"Party","userInterest":{"isFollowing":true}}""")
            .Json("calendar/grp_c/cal_1.ics", "BEGIN:VCALENDAR");
        using var client = await LoginAsync(app);

        var month = await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_tools/calendar/all?date=2026-11-01T10:00:00Z");
        await Assert.That(month.GetProperty("events")[0].GetProperty("title").GetString()).IsEqualTo("Party");
        await Assert.That(month.GetProperty("groups").GetProperty("grp_c").GetProperty("name").GetString()).IsEqualTo("Club");
        // A group VRChat will not show leaves its event without a name; one fetched is kept, so the
        // next month view does not ask for it again.
        await Assert.That(month.GetProperty("groups").TryGetProperty("grp_gone", out _)).IsFalse();
        await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_tools/calendar/all?date=2026-11-01T10:00:00Z");
        await Assert.That(app.Vrchat.CountOf("GET", "groups/grp_c")).IsEqualTo(1);

        var followed = await client.PostAsJsonAsync("/1/accounts/usr_tools/calendar/grp_c/cal_1/follow", new { isFollowing = true });
        await Assert.That(followed.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = await followed.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(body.GetProperty("userInterest").GetProperty("isFollowing").GetBoolean()).IsTrue();
        await Assert.That(app.Vrchat.Calls).Contains("POST calendar/grp_c/cal_1/follow");

        var ics = await client.GetAsync("/1/accounts/usr_tools/calendar/grp_c/cal_1/ics");
        await Assert.That(ics.Content.Headers.ContentType?.MediaType).IsEqualTo("text/calendar");
        await Assert.That(await ics.Content.ReadAsStringAsync()).IsEqualTo("BEGIN:VCALENDAR");
    }

    [Test]
    public async Task Without_a_session_the_tools_answer_409()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await LoginAsync(app);
        await client.DeleteAsync("/1/accounts/usr_tools/session");
        var response = await client.GetAsync("/1/accounts/usr_tools/purchases");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
    }

    // The four lists of invite messages disappeared from the profile page, and a response could only
    // be edited while answering an invite. All four can be read and edited at any time.
    [Test, Regressions.Issue(1447)]
    public async Task Issue_1447_every_list_of_invite_messages_can_be_read_and_edited_at_any_time()
    {
        await using var app = await VrcxScenario.StartAsync();
        var types = new[] { "message", "response", "request", "requestResponse" };
        foreach (var type in types)
        {
            app.Vrchat
                .Json($"message/usr_tools/{type}", $$"""[{"id":"m_{{type}}","slot":0,"message":"old {{type}}","messageType":"{{type}}"}]""")
                .Json($"message/usr_tools/{type}/0", $$"""[{"id":"m_{{type}}","slot":0,"message":"new {{type}}","messageType":"{{type}}"}]""");
        }
        using var client = await LoginAsync(app);

        foreach (var type in types)
        {
            var path = $"/1/accounts/usr_tools/invite-messages/{type}";
            var listed = await client.GetFromJsonAsync<JsonElement>(path);
            await Assert.That(listed[0].GetProperty("message").GetString()).IsEqualTo($"old {type}");

            var saved = await client.PutAsJsonAsync($"{path}/0", new { message = $"new {type}" });
            await Assert.That(saved.StatusCode).IsEqualTo(HttpStatusCode.OK);
            await Assert.That(app.Vrchat.Calls).Contains($"PUT message/usr_tools/{type}/0");
        }
    }
}
