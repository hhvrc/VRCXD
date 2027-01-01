using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Regressions;

[Category("Regression")]
public sealed class FavoriteRegressions
{
    // A favorite list VRChat sent without a display name showed blank. The original's
    // buildFavoriteGroups names the slot "Group 1", "VRC+ Group 1" and so on instead.
    [Test, Issue(688)]
    public async Task Issue_688_a_favorite_group_without_a_display_name_is_named_after_its_slot()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_blank", "Blank");
        app.Vrchat.FavoriteGroup("world", "worlds2", "");
        app.Vrchat.FavoriteGroup("vrcPlusWorld", "vrcPlusWorlds1", "");
        app.Vrchat.FavoriteGroup("world", "worlds3", "Kept");
        app.Vrchat.Favorite("world", "wrld_blank", "worlds2");
        await app.LoginAsync();

        var list = await app.GetJsonAsync(app.AccountPath("favorites?type=world"));

        var names = list.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("name").GetString()!, g => g.GetProperty("displayName").GetString());
        await Assert.That(names["worlds2"]).IsEqualTo("Group 2");
        await Assert.That(names["vrcPlusWorlds1"]).IsEqualTo("VRC+ Group 1");
        await Assert.That(names["worlds3"]).IsEqualTo("Kept");
        await Assert.That(list.GetProperty("favorites")[0].GetProperty("groupDisplayName").GetString()).IsEqualTo("Group 2");
    }

    // Refreshing the favorites after moving or removing one on VRChat left the group counters wrong:
    // a moved favorite counted in both groups, and a removed one stayed.
    [Test, Pr(1749)]
    public async Task Pr_1749_a_refresh_counts_a_moved_favorite_once_and_drops_a_removed_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_moved", "Moved");
        app.Vrchat.World("wrld_dropped", "Dropped");
        app.Vrchat.Favorite("world", "wrld_moved", "worlds1");
        app.Vrchat.Favorite("world", "wrld_dropped", "worlds1");
        app.Vrchat.FavoriteGroup("world", "worlds2");
        await app.LoginAsync();
        await Assert.That(await CountsAsync()).IsEqualTo((2, 0));

        // VRChat gives a moved favorite a new entry id.
        app.Vrchat.Unfavorite("wrld_moved");
        app.Vrchat.Favorite("world", "wrld_moved", "worlds2");
        app.Vrchat.Unfavorite("wrld_dropped");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("favorites/refresh"), null), "refresh");

        await Assert.That(await CountsAsync()).IsEqualTo((0, 1));
        await Assert.That(await app.Api.GetFromJsonAsync<bool>(app.AccountPath("favorites/status?targetId=wrld_dropped"))).IsFalse();

        async Task<(int, int)> CountsAsync()
        {
            var picker = await app.GetJsonAsync(app.AccountPath("favorites/picker?type=world&targetId=wrld_moved"));
            var groups = picker.GetProperty("groups").EnumerateArray().ToDictionary(g => g.GetProperty("name").GetString()!, g => g.GetProperty("count").GetInt32());
            return (groups.GetValueOrDefault("worlds1"), groups.GetValueOrDefault("worlds2"));
        }
    }

    // Ctrl+K found the worlds favorited on VRChat and not the ones kept in a local group.
    [Test, Issue(1852)]
    public async Task Issue_1852_quick_search_finds_a_locally_favorited_world()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_local_gem", "Local Gem");
        await app.LoginAsync();
        // A world is favorited from its page, which has read it from VRChat.
        await app.GetJsonAsync($"/1/worlds/wrld_local_gem?account={app.AccountId}&refresh=true");
        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PostAsJsonAsync(app.AccountPath("favorites/local"), new { type = "World", targetId = "wrld_local_gem", group = "Gems" }), "local favorite");

        var index = await app.GetJsonAsync(app.AccountPath("quick-search"));

        var world = index.GetProperty("favWorlds").EnumerateArray().Single();
        await Assert.That((world.GetProperty("id").GetString(), world.GetProperty("name").GetString())).IsEqualTo(("wrld_local_gem", "Local Gem"));
    }

    // VRC+ gave subscribers four more world favorite groups, and the worlds saved in them could not
    // be reached. They are listed as world groups beside the ordinary ones.
    [Test, Issue(1573)]
    public async Task Issue_1573_the_vrc_plus_world_groups_and_their_worlds_are_listed()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_plus", "Plus World");
        app.Vrchat.Favorite("vrcPlusWorld", "wrld_plus", "vrcPlusWorlds4");
        await app.LoginAsync();

        var picker = await app.GetJsonAsync(app.AccountPath("favorites/picker?type=world&targetId=wrld_plus"));
        var plus = picker.GetProperty("groups").EnumerateArray().Where(g => g.GetProperty("name").GetString()!.StartsWith("vrcPlusWorlds", StringComparison.Ordinal))
            .Select(g => (g.GetProperty("name").GetString()!, g.GetProperty("count").GetInt32())).ToArray();
        await Assert.That(plus).IsEquivalentTo(new[] { ("vrcPlusWorlds1", 0), ("vrcPlusWorlds2", 0), ("vrcPlusWorlds3", 0), ("vrcPlusWorlds4", 1) });

        var favorites = await app.GetJsonAsync(app.AccountPath("favorites?type=World"));
        await Assert.That(favorites.GetProperty("favorites").EnumerateArray().Single().GetProperty("targetId").GetString()).IsEqualTo("wrld_plus");
    }

    // Opening the worlds tab froze the app for seconds with more than a thousand local favorites in
    // many groups. The list is read in a few round trips however many there are.
    [Test, Issue(1320)]
    public async Task Issue_1320_over_a_thousand_local_world_favorites_list_in_a_bounded_number_of_round_trips()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var at = DateTimeOffset.UtcNow;
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < 1200; i++)
            {
                db.Worlds.Add(new World { Id = $"wrld_local{i:D4}", Name = $"World {i}", FirstSeenAt = at });
                db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = app.AccountId!, Type = FavoriteType.World, GroupName = $"Group {i % 40}", TargetId = $"wrld_local{i:D4}", CreatedAt = at.AddSeconds(i) });
            }
            await db.SaveChangesAsync();
        }

        JsonElement favorites = default, groups = default;
        var trips = await app.Sql.CountAsync(async () =>
        {
            favorites = await app.GetJsonAsync(app.AccountPath("favorites/local?type=world"));
            groups = await app.GetJsonAsync(app.AccountPath("favorites/local/groups?type=world"));
        });

        await Assert.That(favorites.GetArrayLength()).IsEqualTo(1200);
        await Assert.That(groups.GetArrayLength()).IsEqualTo(40);
        await Assert.That(trips).IsLessThanOrEqualTo(8).Because(app.Sql.Describe());
    }
}
