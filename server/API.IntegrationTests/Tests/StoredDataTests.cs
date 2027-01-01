using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// What the original kept in its own database (services/database): local favorites, avatar tags and
// time worn, memos, the friend log, the mutual graph and stored notifications. The server owns
// these now; the tests read them back the way the pages do.
public sealed class StoredDataTests
{
    private static async Task<JsonElement[]> ArrayAsync(VrcxScenario app, string path) =>
        (await app.GetJsonAsync(path)).EnumerateArray().ToArray();

    [Test, Regressions.Issue(477)]
    public async Task Issue_477_a_local_player_favorite_does_not_require_a_friendship()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var path = app.AccountPath("favorites/local");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(path,
            new { type = "friend", targetId = "usr_visitor", group = "Visitors" }), "add");
        var listed = await ArrayAsync(app, path + "?type=friend");
        await Assert.That(listed.Single().GetProperty("targetId").GetString()).IsEqualTo("usr_visitor");
    }

    [Test, Regressions.Issue(230)]
    public async Task Issue_230_local_friend_favorites_list_with_their_group_and_a_rename_moves_them_to_the_new_name()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_fav_a", "Fav A");
        app.Vrchat.Friend("usr_fav_b", "Fav B");
        await app.LoginAsync();

        foreach (var id in new[] { "usr_fav_a", "usr_fav_b" })
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("favorites/local"), new { type = "friend", targetId = id, group = "Close" }), "add");
        var listed = await ArrayAsync(app, app.AccountPath("favorites/local?type=friend"));
        await Assert.That(listed.Select(f => (f.GetProperty("targetId").GetString()!, f.GetProperty("groupName").GetString()!))).IsEquivalentTo(new[] { ("usr_fav_a", "Close"), ("usr_fav_b", "Close") });

        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("favorites/local?type=friend&targetId=usr_fav_b&group=Close")), "remove");
        // The rename takes the old name and the new one; the favorites move with it.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("favorites/local/groups"), new { type = "friend", name = "Close", newName = "Closest" }), "rename");

        listed = await ArrayAsync(app, app.AccountPath("favorites/local?type=friend"));
        await Assert.That(listed.Select(f => (f.GetProperty("targetId").GetString()!, f.GetProperty("groupName").GetString()!))).IsEquivalentTo(new[] { ("usr_fav_a", "Closest") });
        var groups = await ArrayAsync(app, app.AccountPath("favorites/local/groups?type=friend"));
        await Assert.That(groups.Select(g => g.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "Closest" });
    }

    [Test]
    public async Task Deleting_a_local_world_group_removes_it_and_what_it_held()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("favorites/local"), new { type = "world", targetId = "wrld_trip", group = "Trips" }), "add trip");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("favorites/local"), new { type = "world", targetId = "wrld_home", group = "Keep" }), "add keep");

        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("favorites/local/groups?type=world&name=Trips")), "delete group");

        var listed = await ArrayAsync(app, app.AccountPath("favorites/local?type=world"));
        await Assert.That(listed.Select(f => f.GetProperty("targetId").GetString()!)).IsEquivalentTo(new[] { "wrld_home" });
        var groups = await ArrayAsync(app, app.AccountPath("favorites/local/groups?type=world"));
        await Assert.That(groups.Select(g => g.GetProperty("name").GetString()!)).IsEquivalentTo(new[] { "Keep" });
    }

    [Test]
    public async Task Avatar_tags_keep_their_colour_or_none_and_replacing_them_with_none_removes_them()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Avatars.Add(new Avatar { Id = "avtr_tagged", Name = "Tagged", FirstSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }

        var put = await app.Api.PutAsJsonAsync(app.AccountPath("avatars/avtr_tagged/tags"), new object[] { new { tag = "wip", color = (string?)null }, new { tag = "dance", color = "blue" } });
        await VrcxScenario.EnsureSuccessAsync(put, "put tags");
        var tags = (await put.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToArray();
        await Assert.That(tags.Select(t => t.GetProperty("tag").GetString()!)).IsEquivalentTo(new[] { "dance", "wip" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(tags[0].GetProperty("color").GetString()).IsEqualTo("blue");
        // No colour is left out of the JSON, which the page reads as none.
        await Assert.That(tags[1].TryGetProperty("color", out var none) && none.ValueKind != JsonValueKind.Null).IsFalse();

        var cleared = await app.Api.PutAsJsonAsync(app.AccountPath("avatars/avtr_tagged/tags"), Array.Empty<object>());
        await Assert.That((await cleared.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task Own_avatars_carry_their_tags_and_the_time_worn_with_zero_for_one_never_worn()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe("usr_tagger", "Tagger");
        app.Vrchat.Avatar("avtr_worn", "Worn", a => a.Author(me.Id, me.DisplayName));
        app.Vrchat.Avatar("avtr_new", "New", a => a.Author(me.Id, me.DisplayName));
        await app.LoginAsync();
        (await app.Api.GetAsync(app.AccountPath("avatars"))).EnsureSuccessStatusCode();
        await using (var db = app.CreateDbContext())
        {
            db.AvatarUsages.Add(new AvatarUsage { OwnerUserId = me.Id, AvatarId = "avtr_worn", LastUsedAt = DateTimeOffset.UtcNow.AddDays(-1), TimeSpent = TimeSpan.FromSeconds(90) });
            await db.SaveChangesAsync();
        }
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("avatars/avtr_worn/tags"), new[] { new { tag = "main", color = "red" } }), "put tags");

        var own = (await ArrayAsync(app, app.AccountPath("avatars"))).ToDictionary(a => a.GetProperty("avatar").GetProperty("id").GetString()!);

        await Assert.That(own["avtr_worn"].GetProperty("timeSpentMs").GetInt64()).IsEqualTo(90_000L);
        await Assert.That(own["avtr_new"].GetProperty("timeSpentMs").GetInt64()).IsEqualTo(0L);
        await Assert.That(own["avtr_worn"].GetProperty("tags")[0].GetProperty("color").GetString()).IsEqualTo("red");
        await Assert.That(own["avtr_new"].GetProperty("tags").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task A_user_memo_is_kept_read_back_and_removed()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_memo", "Memo");
        await app.LoginAsync();

        await Assert.That((await app.GetJsonAsync("/1/users/usr_memo/memo")).GetProperty("memo").GetString()).IsEqualTo("");
        var put = await app.Api.PutAsJsonAsync("/1/users/usr_memo/memo", new { memo = "met at the meetup" });
        await VrcxScenario.EnsureSuccessAsync(put, "put memo");

        var read = await app.GetJsonAsync("/1/users/usr_memo/memo");
        await Assert.That(read.GetProperty("userId").GetString()!).IsEqualTo("usr_memo");
        await Assert.That(read.GetProperty("memo").GetString()).IsEqualTo("met at the meetup");
        await Assert.That(read.GetProperty("updatedAt").ValueKind).IsEqualTo(JsonValueKind.String);

        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync("/1/users/usr_memo/memo"), "delete memo");
        await Assert.That((await app.GetJsonAsync("/1/users/usr_memo/memo")).GetProperty("memo").GetString()).IsEqualTo("");
    }

    [Test]
    public async Task The_friend_log_is_newest_first_and_friends_carry_their_friend_number()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_first_a", "First A");
        app.Vrchat.Friend("usr_first_b", "First B");
        await app.LoginAsync();

        await app.Pipeline.FriendAddAsync(app.Vrchat.User("usr_carol", "Carol"));
        app.Time.Advance(TimeSpan.FromMinutes(5));
        await app.Pipeline.FriendAddAsync(app.Vrchat.User("usr_dave", "Dave"));

        var log = (await ArrayAsync(app, app.AccountPath("friend-log"))).Where(e => e.GetProperty("type").GetString() == "Friend").ToArray();
        await Assert.That(log.Select(e => e.GetProperty("userId").GetString()!)).IsEquivalentTo(new[] { "usr_dave", "usr_carol" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var numbers = (await ArrayAsync(app, app.AccountPath("friends"))).ToDictionary(f => f.GetProperty("userId").GetString()!, f => f.GetProperty("friendNumber").GetInt32());
        // The two at the first sync are 1 and 2; later friends count on from there.
        await Assert.That(new[] { numbers["usr_first_a"], numbers["usr_first_b"] }).IsEquivalentTo(new[] { 1, 2 });
        await Assert.That((numbers["usr_carol"], numbers["usr_dave"])).IsEqualTo((3, 4));
        await Assert.That(log[0].GetProperty("friendNumber").GetInt32()).IsEqualTo(4);
    }

    [Test]
    public async Task The_mutual_graph_lists_every_friend_with_the_links_fetched_and_none_for_the_rest()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_mg_alice", "Alice");
        app.Vrchat.Friend("usr_mg_bob", "Bob");
        app.Vrchat.Friend("usr_mg_carol", "Carol");
        await app.LoginAsync();
        app.Vrchat
            .Json("users/usr_mg_alice/mutuals/friends?n=100&offset=0", """[{"id":"usr_mg_bob","displayName":"Bob"}]""")
            .Status("users/usr_mg_carol/mutuals/friends?n=100&offset=0", HttpStatusCode.Forbidden, """{"error":{"message":"Forbidden","status_code":403}}""");

        var alice = await (await app.Api.PostAsync(app.AccountPath("mutuals/usr_mg_alice/refresh"), null)).Content.ReadFromJsonAsync<JsonElement>();
        var carol = await (await app.Api.PostAsync(app.AccountPath("mutuals/usr_mg_carol/refresh"), null)).Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That((alice.GetProperty("success").GetBoolean(), alice.GetProperty("optedOut").GetBoolean())).IsEqualTo((true, false));
        await Assert.That((carol.GetProperty("success").GetBoolean(), carol.GetProperty("optedOut").GetBoolean())).IsEqualTo((false, true));

        var snapshot = await app.GetJsonAsync(app.AccountPath("mutuals"));
        var friends = snapshot.GetProperty("friends");
        await Assert.That(friends.GetProperty("usr_mg_alice").EnumerateArray().Select(e => e.GetString()!)).IsEquivalentTo(new[] { "usr_mg_bob" });
        // Bob was never fetched and Carol shares nothing: both are still in the graph, without links.
        await Assert.That(friends.GetProperty("usr_mg_bob").GetArrayLength()).IsEqualTo(0);
        await Assert.That(friends.GetProperty("usr_mg_carol").GetArrayLength()).IsEqualTo(0);
        var meta = snapshot.GetProperty("meta");
        await Assert.That(meta.GetProperty("usr_mg_alice").GetProperty("lastFetchedAt").ValueKind).IsEqualTo(JsonValueKind.String);
        await Assert.That(meta.GetProperty("usr_mg_carol").GetProperty("optedOut").GetBoolean()).IsTrue();
        await Assert.That(meta.TryGetProperty("usr_mg_bob", out _)).IsFalse();
        await Assert.That(snapshot.GetProperty("names").GetProperty("usr_mg_bob").GetString()).IsEqualTo("Bob");
    }

    /// <summary>VRChat's stand-in entry for the mutual friends who do not share who they are.</summary>
    private const string HiddenMutual = "usr_00000000-0000-0000-0000-000000000000";

    /// <summary>Starts the mutual graph's full fetch and waits for its end, as the chart's Fetch button does.</summary>
    private static async Task FetchMutualsAsync(VrcxScenario app)
    {
        var before = (await app.GetJsonAsync(app.AccountPath("mutuals/fetch"))).TryGetProperty("lastCompletedAt", out var at) ? at.GetString() : null;
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("mutuals/fetch"), null), "fetch mutuals");
        await VrcxScenario.EventuallyAsync(
            () => app.GetJsonAsync(app.AccountPath("mutuals/fetch")),
            s => !s.GetProperty("running").GetBoolean() && s.TryGetProperty("lastCompletedAt", out var done) && done.GetString() != before);
    }

    // A "Hidden Mutual" node sat in the Mutual Friend graph, tied to everyone with a friend who hides
    // who they are, and came back after Fetch Again. It is never in the graph, fetched or stored.
    [Test, Regressions.Issue(1554), Regressions.Issue(1559), Regressions.Pr(1528)]
    public async Task Issue_1554_the_hidden_mutual_is_left_out_of_the_graph_also_after_fetching_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_hm_alice", "Alice");
        app.Vrchat.Friend("usr_hm_bob", "Bob");
        await app.LoginAsync();
        app.Vrchat.Json("users/usr_hm_alice/mutuals/friends?n=100&offset=0",
            $$"""[{"id":"usr_hm_bob","displayName":"Bob"},{"id":"{{HiddenMutual}}","displayName":"Hidden Mutual"}]""");

        async Task HoldsOnlyRealMutualsAsync(string when)
        {
            var snapshot = await app.GetJsonAsync(app.AccountPath("mutuals"));
            await Assert.That(snapshot.GetProperty("friends").GetProperty("usr_hm_alice").EnumerateArray().Select(e => e.GetString()!)).IsEquivalentTo(new[] { "usr_hm_bob" }).Because(when);
            await Assert.That(snapshot.GetProperty("friends").TryGetProperty(HiddenMutual, out _)).IsFalse().Because(when);
            await Assert.That(snapshot.GetProperty("names").TryGetProperty(HiddenMutual, out _)).IsFalse().Because(when);
        }

        await FetchMutualsAsync(app);
        await HoldsOnlyRealMutualsAsync("after the first fetch");
        app.Time.Advance(TimeSpan.FromMinutes(20));
        await FetchMutualsAsync(app);
        await HoldsOnlyRealMutualsAsync("after fetching again");
        await Assert.That(app.Vrchat.CountOf("GET", "users/usr_hm_alice/mutuals/friends")).IsEqualTo(2);

        // A link to it already stored, as an imported VRCX database holds, is left out as well.
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = HiddenMutual, DisplayName = "Hidden Mutual", IsStub = true, FirstSeenAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow });
            db.MutualFriendLinks.Add(new MutualFriendLink { OwnerUserId = app.AccountId!, FriendUserId = "usr_hm_alice", MutualUserId = HiddenMutual, FetchedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await HoldsOnlyRealMutualsAsync("with a stored link to it");
    }

    // The Friend List had no mutual friend count: each friend's dialog had to be opened to see it.
    [Test, Regressions.Issue(1497)]
    public async Task Issue_1497_the_friend_list_carries_each_friends_mutual_friend_count()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_mc_alice", "Alice");
        app.Vrchat.Friend("usr_mc_bob", "Bob");
        app.Vrchat.Friend("usr_mc_carol", "Carol");
        await app.LoginAsync();
        app.Vrchat
            .Json("users/usr_mc_alice/mutuals/friends?n=100&offset=0", """[{"id":"usr_mc_bob","displayName":"Bob"},{"id":"usr_mc_carol","displayName":"Carol"}]""")
            .Status("users/usr_mc_carol/mutuals/friends?n=100&offset=0", HttpStatusCode.Forbidden, """{"error":{"message":"Forbidden","status_code":403}}""");

        await FetchMutualsAsync(app);
        var friends = (await app.GetJsonAsync(app.AccountPath("friends/details"))).GetProperty("friends").EnumerateArray()
            .ToDictionary(f => f.GetProperty("userId").GetString()!, f => (f.GetProperty("mutualCount").GetInt32(), f.GetProperty("mutualOptedOut").GetBoolean()));

        await Assert.That(friends["usr_mc_alice"]).IsEqualTo((2, false));
        await Assert.That(friends["usr_mc_bob"]).IsEqualTo((0, false));
        await Assert.That(friends["usr_mc_carol"]).IsEqualTo((0, true));
    }

    [Test]
    public async Task Notifications_keep_v1_details_and_v2_data_responses_and_image_as_vrchat_sent_them()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_note_alice", "Alice");
        await app.LoginAsync();
        var invite = app.Vrchat.Notification("invite", alice, n => n.Details(new JsonObject { ["worldId"] = "wrld_x:1", ["worldName"] = "World X", ["imageUrl"] = "https://img/photo" }));
        var boop = app.Vrchat.NotificationV2("boop", new JsonObject
        {
            ["senderUserId"] = alice.Id,
            ["title"] = "Alice booped you",
            ["imageUrl"] = "https://img/boop",
            ["data"] = new JsonObject { ["emojiId"] = "default_wave" },
            ["responses"] = new JsonArray(new JsonObject { ["type"] = "boop", ["text"] = "Boop back", ["icon"] = "reply", ["data"] = "" }),
        });
        await app.Pipeline.NotificationAsync(invite);
        await app.Pipeline.NotificationV2Async(boop);

        var items = (await app.GetJsonAsync(app.AccountPath("notifications?pageSize=500"))).GetProperty("items").EnumerateArray().ToDictionary(n => n.GetProperty("id").GetString()!);

        var v1 = items[invite.Id];
        await Assert.That(v1.GetProperty("version").GetInt32()).IsEqualTo(1);
        await Assert.That(v1.GetProperty("senderUserId").GetString()).IsEqualTo(alice.Id);
        await Assert.That(v1.GetProperty("details").GetProperty("worldName").GetString()).IsEqualTo("World X");
        await Assert.That(v1.GetProperty("details").GetProperty("imageUrl").GetString()).IsEqualTo("https://img/photo");
        var v2 = items[(string)boop["id"]!];
        await Assert.That(v2.GetProperty("version").GetInt32()).IsEqualTo(2);
        await Assert.That(v2.GetProperty("imageUrl").GetString()).IsEqualTo("https://img/boop");
        await Assert.That(v2.GetProperty("details").GetProperty("emojiId").GetString()).IsEqualTo("default_wave");
        await Assert.That(v2.GetProperty("responses")[0].GetProperty("text").GetString()).IsEqualTo("Boop back");
        await Assert.That(v2.GetProperty("seen").GetBoolean()).IsFalse();
    }

    // There was no record of how long each avatar had been worn.
    [Test, Regressions.Pr(1086), Regressions.Issue(1021)]
    public async Task Pr_1086_the_time_an_avatar_is_worn_adds_up_across_swaps()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe("usr_wearer", "Wearer");
        app.Vrchat.Avatar("avtr_first", "First", a => a.Author(me.Id, me.DisplayName));
        app.Vrchat.Avatar("avtr_second", "Second", a => a.Author(me.Id, me.DisplayName));
        me.Set("currentAvatar", "avtr_first");
        await app.LoginAsync();

        async Task WearAsync(string avatarId)
        {
            me.Set("currentAvatar", avatarId);
            await app.Pipeline.UserUpdateAsync();
        }
        app.Time.Advance(TimeSpan.FromMinutes(60));
        await WearAsync("avtr_second");
        app.Time.Advance(TimeSpan.FromMinutes(20));
        await WearAsync("avtr_first");
        app.Time.Advance(TimeSpan.FromMinutes(5));

        var own = (await ArrayAsync(app, app.AccountPath("avatars"))).ToDictionary(a => a.GetProperty("avatar").GetProperty("id").GetString()!, a => TimeSpan.FromMilliseconds(a.GetProperty("timeSpentMs").GetInt64()));

        // The wall clock moves on beside the scenario's, so a little more than the steps.
        await Assert.That(own["avtr_first"]).IsBetween(TimeSpan.FromMinutes(65), TimeSpan.FromMinutes(66));
        await Assert.That(own["avtr_second"]).IsBetween(TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(21));
    }
}
