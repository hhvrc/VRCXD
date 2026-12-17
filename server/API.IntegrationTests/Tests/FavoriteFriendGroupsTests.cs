using System.Net.Http.Json;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The Social tab's Favorite Friends Groups (the original's localFavoriteFriendsGroups): which favorite
// groups make someone a favorite friend, and the setting following a local group's rename and delete.
public sealed class FavoriteFriendGroupsTests
{
    [Test, Regressions.Issue(1907)]
    public async Task Issue_1907_selected_groups_decide_who_is_a_favorite_friend()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var me = app.AccountId!;
        var now = DateTimeOffset.UtcNow;
        await using (var db = app.CreateDbContext())
        {
            foreach (var id in new[] { "usr_g0", "usr_g1", "usr_local" })
                if (!db.Users.Any(u => u.Id == id)) db.Users.Add(new User { Id = id, DisplayName = id });
            db.Favorites.Add(new Favorite { Id = "fvrt_g0", OwnerUserId = me, Type = FavoriteType.Friend, TargetId = "usr_g0", GroupName = "group_0", FirstSeenAt = now, FetchedAt = now });
            db.Favorites.Add(new Favorite { Id = "fvrt_g1", OwnerUserId = me, Type = FavoriteType.Friend, TargetId = "usr_g1", GroupName = "group_1", FirstSeenAt = now, FetchedAt = now });
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = me, Type = FavoriteType.Friend, GroupName = "Close", TargetId = "usr_local", CreatedAt = now });
            await db.SaveChangesAsync();
        }

        async Task<string[]> Favorites()
        {
            await using var db = app.CreateDbContext();
            return [.. (await FavoriteFriends.IdSetAsync(db, me, CancellationToken.None)).Order()];
        }
        var settings = $"/1/accounts/{me}/settings";

        // Nothing selected: every group.
        await Assert.That(await Favorites()).IsEquivalentTo(new[] { "usr_g0", "usr_g1", "usr_local" });

        await app.Api.PutAsJsonAsync(settings, new { favoriteFriendGroups = new[] { "friend:group_1" } });
        await Assert.That(await Favorites()).IsEquivalentTo(new[] { "usr_g1" });

        // Only local groups picked: VRChat's groups no longer count (upstream issue 1907).
        await app.Api.PutAsJsonAsync(settings, new { favoriteFriendGroups = new[] { "local:Close" } });
        await Assert.That(await Favorites()).IsEquivalentTo(new[] { "usr_local" });

        await app.Api.PutAsJsonAsync(settings, new { favoriteFriendGroups = new[] { "friend:group_0", "local:Close" } });
        await Assert.That(await Favorites()).IsEquivalentTo(new[] { "usr_g0", "usr_local" });

        // Renaming the local group keeps it selected under its new name.
        (await app.Api.PutAsJsonAsync($"/1/accounts/{me}/favorites/local/groups", new { type = "Friend", name = "Close", newName = "Closest" })).EnsureSuccessStatusCode();
        var stored = await app.Api.GetFromJsonAsync<AccountSettings>(settings, System.Text.Json.JsonSerializerOptions.Web);
        await Assert.That(stored!.FavoriteFriendGroups).IsEquivalentTo(new[] { "friend:group_0", "local:Closest" });
        await Assert.That(await Favorites()).IsEquivalentTo(new[] { "usr_g0", "usr_local" });

        (await app.Api.DeleteAsync($"/1/accounts/{me}/favorites/local/groups?type=Friend&name=Closest")).EnsureSuccessStatusCode();
        stored = await app.Api.GetFromJsonAsync<AccountSettings>(settings, System.Text.Json.JsonSerializerOptions.Web);
        await Assert.That(stored!.FavoriteFriendGroups).IsEquivalentTo(new[] { "friend:group_0" });
        await Assert.That(await Favorites()).IsEquivalentTo(new[] { "usr_g0" });
    }

    [Test, Regressions.Issue(802)]
    public async Task Issue_802_toggling_the_feed_filter_keeps_the_selected_vrchat_groups_on_historical_rows()
    {
        await using var app = await VrcxScenario.StartAsync();
        var picked = app.Vrchat.Friend("usr_picked", "Picked");
        var unpicked = app.Vrchat.Friend("usr_unpicked", "Unpicked");
        app.Vrchat.Favorite("friend", picked.Id, "group_0");
        app.Vrchat.Favorite("friend", unpicked.Id, "group_1");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(picked, "private");
        await app.Pipeline.FriendOnlineAsync(unpicked, "private");
        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { favoriteFriendGroups = new[] { "friend:group_0" } }), "pick a group");

        async Task<string[]> FilteredAsync() =>
            [.. (await app.GetJsonAsync(app.AccountPath("feed?vip=true"))).EnumerateArray().Select(r => r.GetProperty("userId").GetString()!).Distinct()];
        await Assert.That(await FilteredAsync()).IsEquivalentTo([picked.Id]);
        var all = (await app.GetJsonAsync(app.AccountPath("feed?vip=false"))).EnumerateArray().ToList();
        await Assert.That(all.Select(r => r.GetProperty("userId").GetString()!).Distinct()).IsEquivalentTo([picked.Id, unpicked.Id], TUnit.Assertions.Enums.CollectionOrdering.Any);
        foreach (var row in all)
            await Assert.That(row.GetProperty("isFavorite").GetBoolean()).IsEqualTo(row.GetProperty("userId").GetString() == picked.Id);
        await Assert.That(await FilteredAsync()).IsEquivalentTo([picked.Id]);
    }

    // With only some local favorite groups picked, the Feed's Favorites filter still showed the
    // friends of the groups that were not.
    [Test, Regressions.Issue(1879)]
    public async Task Issue_1879_the_feed_favorites_filter_leaves_out_local_groups_that_are_not_picked()
    {
        await using var app = await VrcxScenario.StartAsync();
        var picked = app.Vrchat.Friend("usr_picked", "Picked");
        var unpicked = app.Vrchat.Friend("usr_unpicked", "Unpicked");
        await app.LoginAsync();
        foreach (var (friend, group) in new[] { (picked, "Close"), (unpicked, "Others") })
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("favorites/local"), new { type = "Friend", targetId = friend.Id, group }), "local favorite");
        await app.Pipeline.FriendOnlineAsync(picked, "private");
        await app.Pipeline.FriendOnlineAsync(unpicked, "private");

        async Task<string[]> FavoritesFeedAsync() =>
            [.. (await app.GetJsonAsync(app.AccountPath("feed?vip=true"))).EnumerateArray().Select(r => r.GetProperty("userId").GetString()!).Distinct().Order()];
        await Assert.That(await FavoritesFeedAsync()).IsEquivalentTo(new[] { picked.Id, unpicked.Id });

        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { favoriteFriendGroups = new[] { "local:Close" } }), "pick a group");

        await Assert.That(await FavoritesFeedAsync()).IsEquivalentTo(new[] { picked.Id });
    }
}
