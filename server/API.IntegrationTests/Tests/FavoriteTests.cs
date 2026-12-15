using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The favorite dialog, with VRChat faked.
public sealed class FavoriteTests
{
    private const string Account = "usr_favorites_account";

    private static async Task<HttpClient> LoginAsync(VrcxScenario app)
    {
        app.Vrchat
            .Json("auth/user", $$"""{"id":"{{Account}}","displayName":"Favorites","username":"favorites","tags":["system_supporter"]}""")
            .Json("auth/user/favoritelimits", """{"maxFavoriteGroups":{"avatar":2,"friend":1,"world":1,"vrcPlusWorld":1},"maxFavoritesPerGroup":{"avatar":50,"friend":150,"world":100,"vrcPlusWorld":100}}""");
        // The scenario's client returns from the login only once its background sync is done, so the
        // sync cannot replace favorites a test adds after it.
        var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "favorites", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        return client;
    }

    [Test]
    public async Task Adding_shows_in_the_group_count_and_removing_clears_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string world = "wrld_favorite_add";
        app.Vrchat
            .Json("favorites", $$"""{"id":"fvrt_add","type":"world","favoriteId":"{{world}}","tags":["worlds1"]}""")
            .Json($"favorites/{world}", """{"success":{"message":"ok","status_code":200}}""");
        using var client = await LoginAsync(app);

        var added = await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites", new { type = "world", targetId = world, group = "worlds1" });
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        // The group goes as the one entry of the tags array, as the original sends it.
        var sent = JsonDocument.Parse(app.Vrchat.Requests.Last(r => r.Call == "POST favorites").Body!).RootElement;
        await Assert.That(sent.GetProperty("tags")[0].GetString()).IsEqualTo("worlds1");

        var picker = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/favorites/picker?type=world&targetId={world}");
        var groups = picker.GetProperty("groups");
        await Assert.That(groups.GetArrayLength()).IsEqualTo(2);
        await Assert.That(groups[0].GetProperty("name").GetString()).IsEqualTo("worlds1");
        await Assert.That(groups[0].GetProperty("count").GetInt32()).IsEqualTo(1);
        await Assert.That(groups[1].GetProperty("displayName").GetString()).IsEqualTo("VRC+ Group 1");
        await Assert.That(picker.GetProperty("current").GetProperty("name").GetString()).IsEqualTo("worlds1");
        await Assert.That(picker.GetProperty("isSupporter").GetBoolean()).IsTrue();
        await Assert.That(await client.GetFromJsonAsync<bool>($"/1/accounts/{Account}/favorites/status?targetId={world}")).IsTrue();

        var removed = await client.DeleteAsync($"/1/accounts/{Account}/favorites/{world}");
        await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Calls).Contains($"DELETE favorites/{world}");
        await Assert.That(await client.GetFromJsonAsync<bool>($"/1/accounts/{Account}/favorites/status?targetId={world}")).IsFalse();
    }

    [Test]
    public async Task A_vrc_plus_world_group_counts_as_a_world()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string world = "wrld_favorite_plus";
        app.Vrchat.Json("favorites", $$"""{"id":"fvrt_plus","type":"vrcPlusWorld","favoriteId":"{{world}}","tags":["vrcPlusWorlds1"]}""");
        using var client = await LoginAsync(app);

        await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites", new { type = "vrcPlusWorld", targetId = world, group = "vrcPlusWorlds1" });

        var picker = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/favorites/picker?type=world&targetId={world}");
        await Assert.That(picker.GetProperty("current").GetProperty("displayName").GetString()).IsEqualTo("VRC+ Group 1");
    }

    [Test]
    public async Task A_refused_favorite_is_not_stored()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string world = "wrld_favorite_refused";
        app.Vrchat.Status("favorites", HttpStatusCode.BadRequest, """{"error":{"message":"Full","status_code":400}}""");
        using var client = await LoginAsync(app);

        var added = await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites", new { type = "world", targetId = world, group = "worlds1" });

        await Assert.That(added.IsSuccessStatusCode).IsFalse();
        await Assert.That(await client.GetFromJsonAsync<bool>($"/1/accounts/{Account}/favorites/status?targetId={world}")).IsFalse();
    }

    // Local avatar favorites have no cap of VRChat's 50 per group: the 60th is stored like the first.
    [Test, Regressions.Pr(845)]
    public async Task Pr_845_a_local_avatar_group_holds_more_than_vrchats_group_limit()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = await LoginAsync(app);

        for (var i = 0; i < 60; i++)
        {
            var added = await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites/local", new { type = "avatar", targetId = $"avtr_many{i:D2}", group = "Many" });
            await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        }

        var picker = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/favorites/picker?type=avatar&targetId=avtr_many59");
        var local = picker.GetProperty("local").EnumerateArray().Single(g => g.GetProperty("name").GetString() == "Many");
        await Assert.That(local.GetProperty("count").GetInt32()).IsEqualTo(60);
        await Assert.That(local.GetProperty("contains").GetBoolean()).IsTrue();
        await Assert.That(await client.GetFromJsonAsync<bool>($"/1/accounts/{Account}/favorites/status?targetId=avtr_many59")).IsTrue();
    }

    [Test]
    public async Task Local_groups_need_no_vrchat_and_can_be_emptied()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string avatar = "avtr_favorite_local";
        using var client = await LoginAsync(app);

        var added = await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites/local", new { type = "avatar", targetId = avatar, group = "Nice" });
        await Assert.That(added.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var again = await client.PostAsJsonAsync($"/1/accounts/{Account}/favorites/local", new { type = "avatar", targetId = avatar, group = "Nice" });
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        var picker = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/favorites/picker?type=avatar&targetId={avatar}");
        var local = picker.GetProperty("local")[0];
        await Assert.That(local.GetProperty("name").GetString()).IsEqualTo("Nice");
        await Assert.That(local.GetProperty("count").GetInt32()).IsEqualTo(1);
        await Assert.That(local.GetProperty("contains").GetBoolean()).IsTrue();
        var list = await client.GetFromJsonAsync<JsonElement>($"/1/accounts/{Account}/favorites/local?type=avatar");
        await Assert.That(list.EnumerateArray().Any(f => f.GetProperty("targetId").GetString() == avatar)).IsTrue();

        await client.DeleteAsync($"/1/accounts/{Account}/favorites/local?type=avatar&targetId={avatar}&group=Nice");
        await Assert.That(await client.GetFromJsonAsync<bool>($"/1/accounts/{Account}/favorites/status?targetId={avatar}")).IsFalse();
    }
}
