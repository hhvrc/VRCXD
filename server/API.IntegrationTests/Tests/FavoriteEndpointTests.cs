using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The favorites endpoints answer through Common/Features/Favorites since they left the accounts
// controller. The routes, statuses and problem types are the contract and did not change with the
// move; these pin the parts no other test asks for.
public sealed class FavoriteEndpointTests
{
    [Test]
    public async Task The_list_of_an_unknown_account_answers_account_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.GetAsync("/1/accounts/usr_nobody/favorites?type=friend"))).IsEqualTo((HttpStatusCode.NotFound, "Account.NotFound"));
    }

    [Test]
    public async Task What_goes_to_vrchat_answers_no_live_session_without_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        Task<HttpResponseMessage>[] requests =
        [
            app.Api.PostAsync("/1/accounts/usr_nobody/favorites/refresh", null),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/favorites/usr_x"),
            app.Api.GetAsync("/1/accounts/usr_nobody/favorites/picker?type=friend"),
            app.Api.GetAsync("/1/accounts/usr_nobody/favorites/slots?type=friend"),
            app.Api.GetAsync("/1/accounts/usr_nobody/favorites/world-occupants"),
            app.Api.PostAsync("/1/accounts/usr_nobody/favorites/local/refresh?type=world&targetId=wrld_x", null),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/favorites/groups/friend/group_0"),
        ];
        foreach (var request in requests)
            await Assert.That(await VrcxScenario.ProblemAsync(request)).IsEqualTo((HttpStatusCode.Conflict, "Account.NoLiveSession"));
    }

    [Test]
    public async Task An_account_with_no_favorites_reads_empty()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await Assert.That((await app.GetJsonAsync(app.AccountPath("favorites/status?targetId=usr_x"))).GetBoolean()).IsFalse();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("favorites/local?type=friend"))).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("favorites/local/groups?type=friend"))).GetArrayLength()).IsEqualTo(0);
        var favorites = await app.GetJsonAsync(app.AccountPath("favorites?type=friend"));
        await Assert.That(favorites.GetProperty("favorites").GetArrayLength()).IsEqualTo(0);
    }

    // A favorite's group is its first tag, as the original's applyFavorite reads it (tags[0]). The full
    // sync looked for a tag starting with group_ first, so a favorite with more than one tag changed
    // group between being added and the next sync.
    [Test]
    public async Task A_favorite_is_in_the_group_its_first_tag_names_when_added_and_after_a_full_sync()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string world = "wrld_favorite_tags";
        await app.LoginAsync();
        app.Vrchat.Json("POST", "favorites", $$"""{"id":"fvrt_tags","type":"world","favoriteId":"{{world}}","tags":["worlds2","group_0"]}""");

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("favorites"), new { type = "world", targetId = world, group = "worlds2" }), "add");
        await Assert.That(await GroupAsync()).IsEqualTo("worlds2");

        app.Vrchat.Favorite("world", world, "worlds2").Set("tags", new[] { "worlds2", "group_0" });
        await app.SyncAsync();
        await Assert.That(await GroupAsync()).IsEqualTo("worlds2");

        async Task<string?> GroupAsync()
        {
            await using var db = app.CreateDbContext();
            return db.Favorites.Single(f => f.OwnerUserId == app.AccountId && f.TargetId == world).GroupName;
        }
    }
}
