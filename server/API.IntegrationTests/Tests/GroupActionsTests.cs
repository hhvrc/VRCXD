using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// The group pop-up and the avatar picture lookup, with VRChat faked.
public sealed class GroupActionsTests
{
    private const string Account = "usr_groups_account";

    private static async Task<HttpClient> LoginAsync(VrcxScenario app)
    {
        app.Vrchat.Json("auth/user", $$"""{"id":"{{Account}}","displayName":"Groups","username":"groups"}""");
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "groups", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return client;
    }

    [Test]
    public async Task Details_show_the_group_and_its_instances()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_details";
        app.Vrchat
            .Json($"groups/{group}", """{"id":"grp_details","name":"Live","memberCount":7}""")
            .Json($"users/{Account}/instances/groups/{group}", """{"instances":[{"location":"wrld_a:1~group(grp_details)"}]}""");
        using var client = await LoginAsync(app);

        var details = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/groups/{group}/details");

        await Assert.That(details.GetProperty("group").GetProperty("memberCount").GetInt32()).IsEqualTo(7);
        await Assert.That(details.GetProperty("instances").GetProperty("instances").GetArrayLength()).IsEqualTo(1);
        await Assert.That(details.GetProperty("joinCount").GetInt32()).IsEqualTo(0);
    }

    // A group's instance managers saw only the instances their own list showed them. With
    // group-instance-manage (or every permission) the pop-up asks the moderation endpoint instead,
    // once, and hands its bare array on in the usual { instances } shape.
    [Test, Regressions.Issue(1964), Regressions.Pr(1967)]
    [Arguments("group-instance-manage")]
    [Arguments("*")]
    public async Task Issue_1964_an_instance_manager_lists_the_instances_from_the_moderation_endpoint(string permission)
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_managed";
        app.Vrchat
            .Json($"groups/{group}", $$$"""{"id":"grp_managed","name":"Managed","myMember":{"permissions":["{{{permission}}}"]}}""")
            .Json($"groups/{group}/instances", """[{"location":"wrld_a:1~group(grp_managed)"},{"location":"wrld_b:2~group(grp_managed)"}]""");
        using var client = await LoginAsync(app);

        var details = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/groups/{group}/details");

        await Assert.That(details.GetProperty("instances").GetProperty("instances").GetArrayLength()).IsEqualTo(2);
        await Assert.That(app.Vrchat.CountOf("GET", $"groups/{group}/instances")).IsEqualTo(1);
        app.Vrchat.AssertNotCalled("GET", $"users/{Account}/instances/groups/{group}");
    }

    [Test, Regressions.Issue(1964)]
    public async Task Issue_1964_a_member_without_instance_management_keeps_their_own_list()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_plain";
        app.Vrchat
            .Json($"groups/{group}", """{"id":"grp_plain","name":"Plain","myMember":{"permissions":["group-audit-view"]}}""")
            .Json($"users/{Account}/instances/groups/{group}", """{"instances":[{"location":"wrld_a:1~group(grp_plain)"}]}""");
        using var client = await LoginAsync(app);

        var details = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/groups/{group}/details");

        await Assert.That(details.GetProperty("instances").GetProperty("instances").GetArrayLength()).IsEqualTo(1);
        app.Vrchat.AssertNotCalled("GET", $"groups/{group}/instances");
    }

    [Test]
    public async Task Hidden_instances_still_give_the_group()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_hidden";
        app.Vrchat
            .Json($"groups/{group}", """{"id":"grp_hidden","name":"Live"}""")
            .Status($"users/{Account}/instances/groups/{group}", HttpStatusCode.Forbidden, """{"error":{"message":"Forbidden","status_code":403}}""");
        using var client = await LoginAsync(app);

        var response = await client.GetAsync($"/1/accounts/{Account}/groups/{group}/details");

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task A_group_vrchat_does_not_have_is_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_missing";
        app.Vrchat.Status($"groups/{group}", HttpStatusCode.NotFound, """{"error":{"message":"Not found","status_code":404}}""");
        using var client = await LoginAsync(app);

        var response = await client.GetAsync($"/1/accounts/{Account}/groups/{group}/details");

        await Assert.That(response.IsSuccessStatusCode).IsFalse();
    }

    [Test]
    public async Task Posts_pass_through_and_leaving_reaches_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_posts";
        app.Vrchat
            .Json($"groups/{group}/posts", """{"posts":[{"id":"gpost_1","title":"Hello"}]}""")
            .Json($"groups/{group}/leave", "{}");
        using var client = await LoginAsync(app);

        var posts = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/groups/{group}/posts");
        var left = await client.PostAsync($"/1/accounts/{Account}/groups/{group}/leave", null);

        await Assert.That(posts.GetProperty("posts")[0].GetProperty("title").GetString()).IsEqualTo("Hello");
        await Assert.That(left.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Calls).Contains($"POST groups/{group}/leave");
    }

    // A group's pop-up did not say when the account was last in one of its instances.
    [Test, Regressions.Pr(1351)]
    public async Task Pr_1351_the_group_details_say_when_the_account_was_last_in_one_of_its_instances()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string group = "grp_visited";
        app.Vrchat.Json($"groups/{group}", """{"id":"grp_visited","name":"Visited"}""");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-group-visit");
        var start = app.Time.GetUtcNow().AddHours(-5);
        start = new DateTimeOffset(start.Ticks - start.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(start));
        var before = await app.GetJsonAsync(app.AccountPath($"groups/{group}/details"));
        await Assert.That(before.TryGetProperty("lastVisit", out _)).IsFalse();

        await pc.SendLogAsync(GameLog.Location($"wrld_a:1~group({group})~groupAccessType(public)~region(eu)", "A").At(start.AddHours(1)));
        await pc.SendLogAsync(GameLog.Location($"wrld_b:2~group({group})~groupAccessType(plus)~region(eu)", "B").At(start.AddHours(2)));
        await pc.SendLogAsync(GameLog.Location("wrld_c:3~group(grp_other)~groupAccessType(public)~region(eu)", "C").At(start.AddHours(3)));

        var details = await app.GetJsonAsync(app.AccountPath($"groups/{group}/details"));
        await Assert.That(details.GetProperty("lastVisit").GetDateTimeOffset()).IsEqualTo(start.AddHours(2));
        await Assert.That(details.GetProperty("joinCount").GetInt32()).IsEqualTo(2);
    }

    [Test]
    public async Task A_picture_the_server_has_seen_finds_its_avatar()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string avatar = "avtr_lookup";
        const string file = "file_0a1b2c3d-1111-2222-3333-444455556666";
        await using (var db = app.CreateDbContext())
        {
            db.Avatars.Add(new Avatar { Id = avatar, Name = "Seen", FirstSeenAt = DateTimeOffset.UtcNow, ImageUrl = $"https://api.vrchat.cloud/api/1/file/{file}/1/file" });
            await db.SaveChangesAsync();
        }
        app.Vrchat.Json($"file/{file}", """{"id":"x","ownerId":"usr_owner","name":"Avatar - Seen - Image - 2024","tags":[]}""");
        using var client = await LoginAsync(app);

        var found = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/avatars/lookup?imageUrl={Uri.EscapeDataString($"https://api.vrchat.cloud/api/1/image/{file}/1/256")}&userId=usr_other");

        await Assert.That(found.GetProperty("avatarId").GetString()).IsEqualTo(avatar);
    }
}
