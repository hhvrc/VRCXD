using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Ingestion;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Regressions;

[Category("Regression")]
public sealed class FriendRegressions
{
    private static async Task<JsonElement[]> FriendLogAsync(VrcxScenario app) =>
        (await app.GetJsonAsync(app.AccountPath("friend-log"))).EnumerateArray().ToArray();

    // A friend whose name changed (a Steam "Name 1a2b" account getting a real VRChat name) showed
    // up as unfriended. It must be a name change, through both the pipeline and the next friend sync.
    // This pins the port's behaviour for a rename under the same usr_ id. It does not reproduce the
    // reported trigger, a Steam account moved to a VRChat account under a new usr_ id: friendships
    // follow the id, so that would still read as an unfriend and a new friend.
    [Test, Issue(1228)]
    public async Task Issue_1228_a_friend_changing_their_name_is_a_name_change_not_an_unfriend()
    {
        await using var app = await VrcxScenario.StartAsync();
        var newcomer = app.Vrchat.Friend("usr_newcomer", "Newcomer 89d9", u => u.OnlineAt("wrld_a:1~region(eu)"));
        await app.LoginAsync();

        newcomer.Name("Newcomer");
        await app.Pipeline.FriendUpdateAsync(newcomer);
        await app.Jobs.FriendSyncAsync();

        var log = await FriendLogAsync(app);
        await Assert.That(log.Select(e => e.GetProperty("type").GetString())).DoesNotContain("Unfriend");
        var rename = log.Single(e => e.GetProperty("type").GetString() == "DisplayName");
        await Assert.That((rename.GetProperty("previousDisplayName").GetString(), rename.GetProperty("displayName").GetString())).IsEqualTo(("Newcomer 89d9", "Newcomer"));
        var friends = await app.GetJsonAsync(app.AccountPath("friends"));
        await Assert.That(friends.EnumerateArray().Single().GetProperty("displayName").GetString()).IsEqualTo("Newcomer");
    }

    // With more than 5000 friends the list stopped at 5000.
    [Test, Issue(1142)]
    public async Task Issue_1142_a_friend_list_past_five_thousand_is_synced_whole()
    {
        await using var app = await VrcxScenario.StartAsync();
        for (var i = 0; i < 6085; i++) app.Vrchat.Friend($"usr_crowd{i:D5}", $"Friend {i}");

        await app.LoginAsync();

        var friends = await app.GetJsonAsync(app.AccountPath("friends"));
        await Assert.That(friends.GetArrayLength()).IsEqualTo(6085);
    }

    // The friend list took long to appear after logging in, behind slower reads of the account's
    // groups. It is stored first and can be read while the rest is still coming.
    [Test, Pr(1116)]
    public async Task Pr_1116_the_friend_list_is_there_while_the_groups_are_still_loading()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        app.Vrchat.Friend("usr_early", "Early");
        var groups = app.Vrchat.Hold("GET", "users/usr_me/groups");

        var login = app.LoginAsync();
        await groups.Arrived;
        var friends = await app.GetJsonAsync("/1/accounts/usr_me/friends");
        var stillLoading = !login.IsCompleted;
        groups.Release();
        await login;

        await Assert.That(stillLoading).IsTrue();
        await Assert.That(friends.EnumerateArray().Single().GetProperty("displayName").GetString()).IsEqualTo("Early");
    }

    // Rows deleted from the friend log came back after closing and reopening the app.
    [Test, Issue(1262)]
    public async Task Issue_1262_rows_removed_from_the_friend_log_stay_removed_after_a_restart()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_old1", "Old One");
        app.Vrchat.Friend("usr_old2", "Old Two");
        await app.LoginAsync();
        var dave = app.Vrchat.User("usr_dave", "Dave");
        await app.Pipeline.FriendAddAsync(dave);
        await app.Pipeline.FriendDeleteAsync(dave);
        var keys = (await FriendLogAsync(app)).Where(e => e.GetProperty("userId").GetString() == "usr_dave").Select(e => e.GetProperty("key").GetString()!).ToList();
        await Assert.That(keys.Count).IsEqualTo(2);

        foreach (var key in keys)
            await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"friend-log/{Uri.EscapeDataString(key)}"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await app.RestartAsync();
        await app.Jobs.FriendSyncAsync();

        await Assert.That((await FriendLogAsync(app)).Select(e => e.GetProperty("userId").GetString())).DoesNotContain("usr_dave");
    }

    // A friend added while the app was open could not be found in Quick Search until a restart:
    // their entry had an empty name. The index must hold them by name as soon as VRChat says so.
    [Test, Pr(1962)]
    public async Task Pr_1962_a_friend_added_mid_session_is_in_the_quick_search_index_by_name_without_a_new_login()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_qs_oldfriend", "Old Friend");
        await app.LoginAsync();
        var before = await app.GetJsonAsync(app.AccountPath("quick-search"));
        await Assert.That(before.GetProperty("friends").EnumerateArray().Select(f => f.GetProperty("id").GetString()!)).IsEquivalentTo(["usr_qs_oldfriend"]);

        var newFriend = app.Vrchat.User("usr_qs_newfriend", "New Friend");
        await app.Pipeline.FriendAddAsync(newFriend);

        var index = await app.GetJsonAsync(app.AccountPath("quick-search"));
        var names = index.GetProperty("friends").EnumerateArray().ToDictionary(f => f.GetProperty("id").GetString()!, f => f.GetProperty("name").GetString());
        await Assert.That(names.Keys).IsEquivalentTo(["usr_qs_oldfriend", "usr_qs_newfriend"]);
        await Assert.That(names["usr_qs_newfriend"]).IsEqualTo("New Friend");
        await Assert.That(names["usr_qs_oldfriend"]).IsEqualTo("Old Friend");
    }

    // A friend removed (by VRChat's friend-delete, or by unfriending from the Friend List) stayed in
    // the friends list, the friend log missed the unfriend and Quick Search still found them, unless
    // their user dialog was open. The server has no dialog to wait for: both ways end the friendship
    // at once everywhere.
    [Test, Issue(1972), Pr(1973)]
    public async Task Issue_1972_a_removed_friend_leaves_the_friends_list_and_quick_search_and_is_logged()
    {
        await using var app = await VrcxScenario.StartAsync();
        var dave = app.Vrchat.Friend("usr_dave", "Dave");
        app.Vrchat.Friend("usr_erin", "Erin");
        app.Vrchat.Friend("usr_kept", "Kept");
        await app.LoginAsync();

        await app.Pipeline.FriendDeleteAsync(dave);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("friends/usr_erin")), "unfriend");

        app.Vrchat.AssertCalled("DELETE", "auth/user/friends/usr_erin");
        var friends = await app.GetJsonAsync(app.AccountPath("friends"));
        await Assert.That(friends.EnumerateArray().Select(f => f.GetProperty("userId").GetString()!)).IsEquivalentTo(["usr_kept"]);
        var index = await app.GetJsonAsync(app.AccountPath("quick-search"));
        await Assert.That(index.GetProperty("friends").EnumerateArray().Select(f => f.GetProperty("id").GetString()!)).IsEquivalentTo(["usr_kept"]);
        var unfriended = (await FriendLogAsync(app)).Where(e => e.GetProperty("type").GetString() == "Unfriend").Select(e => e.GetProperty("userId").GetString()!);
        await Assert.That(unfriended).IsEquivalentTo(["usr_dave", "usr_erin"]);
    }

    // Friend requests did not appear in the Friend Log. The original logs the ones the account
    // sends (and withdraws) through VRCX; so does the server.
    [Test, Issue(1046)]
    public async Task Issue_1046_friend_requests_sent_and_withdrawn_through_vrcx_are_in_the_friend_log()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_erin", "Erin");
        await app.LoginAsync();

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("friend-requests/usr_erin"), null), "send request");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("friend-requests/usr_erin")), "withdraw request");

        app.Vrchat.AssertCalled("POST", "user/usr_erin/friendRequest");
        var types = (await FriendLogAsync(app)).Where(e => e.GetProperty("userId").GetString() == "usr_erin").Select(e => e.GetProperty("type").GetString()!).ToList();
        await Assert.That(types).IsEquivalentTo(["FriendRequest", "CancelFriendRequest"]);
    }

    // Unfavoriting a friend while they were pending offline left them stuck as online. The pending
    // transition must land after its delay whatever happens to favorites in between.
    [Test, Issue(733)]
    public async Task Issue_733_a_friend_pending_offline_goes_offline_after_the_delay_even_when_unfavorited_meanwhile()
    {
        await using var app = await VrcxScenario.StartAsync();
        var frank = app.Vrchat.Friend("usr_frank", "Frank", u => u.OnlineAt("wrld_f:1~region(eu)"));
        app.Vrchat.Favorite("friend", frank.Id, "group_0");
        await app.LoginAsync();
        await app.Pipeline.FriendLocationAsync(frank, "wrld_f:2~region(eu)");

        await app.Pipeline.FriendOfflineAsync(frank);
        app.Vrchat.Unfavorite(frank.Id);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("favorites/refresh"), null), "favorites refresh");
        async Task<string?> StateAsync() =>
            (await app.GetJsonAsync(app.AccountPath("friends"))).EnumerateArray().Single(f => f.GetProperty("userId").GetString() == frank.Id).GetProperty("state").GetString();
        await Assert.That(await StateAsync()).IsEqualTo("online");

        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);

        await Assert.That(await StateAsync()).IsEqualTo("offline");
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Favorites.AnyAsync(f => f.TargetId == frank.Id)).IsFalse();
    }

    // "Left group" notifications for groups never left, every few minutes: a resync with the same
    // group list must not end memberships, and a real leave is recorded once.
    [Test, Issue(790)]
    public async Task Issue_790_an_unchanged_group_list_never_ends_a_membership()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var club = app.Vrchat.Group("grp_club", "Club");
        var guild = app.Vrchat.Group("grp_guild", "Guild");
        app.Vrchat.Member(me.Id, club, representing: true);
        app.Vrchat.Member(me.Id, guild);
        await app.LoginAsync();

        await app.Jobs.FullSyncAsync();
        await app.Jobs.FullSyncAsync();
        await using (var db = app.CreateDbContext())
        {
            var memberships = await db.GroupMembers.Where(m => m.UserId == me.Id).ToListAsync();
            await Assert.That(memberships.Count).IsEqualTo(2);
            await Assert.That(memberships.All(m => m.LeftAt == null)).IsTrue();
            await Assert.That(await db.Notifications.CountAsync(n => n.OwnerUserId == me.Id && n.Type == "groupChange")).IsEqualTo(0);
        }

        app.Vrchat.LeaveGroup(me.Id, guild.Id);
        await app.Jobs.FullSyncAsync();
        await app.Jobs.FullSyncAsync();
        await using (var db = app.CreateDbContext())
        {
            var memberships = await db.GroupMembers.Where(m => m.UserId == me.Id).ToListAsync();
            await Assert.That(memberships.Single(m => m.GroupId == club.Id).LeftAt).IsNull();
            await Assert.That(memberships.Count(m => m.GroupId == guild.Id)).IsEqualTo(1);
            await Assert.That(memberships.Single(m => m.GroupId == guild.Id).LeftAt).IsNotNull();
            var notices = await db.Notifications.Where(n => n.OwnerUserId == me.Id && n.Type == "groupChange").Select(n => new { n.Message, n.Link }).ToListAsync();
            await Assert.That(notices.Count).IsEqualTo(1);
            await Assert.That((notices[0].Message, notices[0].Link)).IsEqualTo(("Left group", $"group:{guild.Id}"));
        }
    }

    // Removing a favorite VRChat had already dropped (404) kept a phantom favorite.
    [Test, Issue(269)]
    public async Task Issue_269_removing_a_favorite_vrchat_already_dropped_clears_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = app.CreateDbContext())
        {
            if (!db.Users.Any(u => u.Id == "usr_gone")) db.Users.Add(new VRCX.Common.VrcxDb.User { Id = "usr_gone", DisplayName = "Gone" });
            db.Favorites.Add(new VRCX.Common.VrcxDb.Favorite { Id = "fvrt_gone", OwnerUserId = app.AccountId!, Type = VRCX.Common.VrcxDb.FavoriteType.Friend, TargetId = "usr_gone", GroupName = "group_0", FirstSeenAt = now, FetchedAt = now });
            await db.SaveChangesAsync();
        }

        // The fake answers 404 for a favorite it does not have, as VRChat does.
        var removed = await app.Api.DeleteAsync(app.AccountPath("favorites/usr_gone"));
        await Assert.That((int)removed.StatusCode).IsEqualTo(204);
        app.Vrchat.AssertCalled("DELETE", "favorites/usr_gone");
        await using var check = app.CreateDbContext();
        await Assert.That(check.Favorites.Any(f => f.TargetId == "usr_gone")).IsFalse();
    }

    // VRChat moved the user icon from userIcon to iconUrl; a friend with only iconUrl must keep it.
    [Test, Pr(1886)]
    public async Task Pr_1886_the_icon_vrchat_sends_as_iconUrl_is_kept_and_preferred()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string Icon = "https://api.vrchat.cloud/api/1/file/file_icon-1886/1/file";
        app.Vrchat.Friend("usr_icon", "Icon Friend", u => u.Set("iconUrl", Icon).Set("userIcon", ""));
        await app.LoginAsync();
        await app.Jobs.FriendSyncAsync();

        var user = await app.GetJsonAsync($"/1/users/usr_icon?account={app.AccountId}");
        await Assert.That(user.GetProperty("iconUrl").GetString()).IsEqualTo(Icon);
        var friend = (await app.GetJsonAsync(app.AccountPath("friends"))).EnumerateArray().Single();
        await Assert.That(friend.GetProperty("thumbnailImageUrl").GetString()).IsEqualTo(Icon);
    }

    // VRChat's default robot image replaced a friend's real avatar picture.
    [Test, Issue(275)]
    public async Task Issue_275_the_default_robot_image_does_not_replace_the_last_avatar()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string Real = "https://api.vrchat.cloud/api/1/file/file_real-275/1/file";
        const string Robot = "https://api.vrchat.cloud/api/1/file/file_0e8c4e32-7444-44ea-ade4-313c010d4bae/1/file";
        var friend = app.Vrchat.Friend("usr_robot", "Robot Friend", u => u.Set("currentAvatarImageUrl", Real).Set("currentAvatarThumbnailImageUrl", Real));
        await app.LoginAsync();
        await app.Jobs.FriendSyncAsync();

        friend.Set("currentAvatarImageUrl", Robot).Set("currentAvatarThumbnailImageUrl", Robot);
        await app.Pipeline.FriendUpdateAsync(friend);

        var user = await app.GetJsonAsync($"/1/users/usr_robot?account={app.AccountId}");
        await Assert.That(user.GetProperty("currentAvatarImageUrl").GetString()).IsEqualTo(Real);
    }

    // Friends who were on the website or in the app showed no status until their profile was
    // opened. The list says Active and which status they chose as soon as VRChat says so.
    [Test, Pr(1734)]
    public async Task Pr_1734_a_friend_active_outside_the_game_is_listed_with_their_status()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_web", "Alice");
        await app.LoginAsync();

        alice.Status("ask me", "on the website");
        await app.Pipeline.FriendActiveAsync(alice);

        var friend = (await app.GetJsonAsync(app.AccountPath("friends"))).EnumerateArray().Single();
        await Assert.That((friend.GetProperty("state").GetString(), friend.GetProperty("status").GetString())).IsEqualTo(("active", "ask me"));
    }

    // Logging in ended with "unable to retrieve friend list" and threw the user straight out. A
    // friend list VRChat cannot give keeps the login, and the next sync brings the friends.
    [Test, Issue(1689)]
    public async Task Issue_1689_a_friend_list_that_fails_at_login_does_not_log_the_account_out()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_late_list", "Alice");
        var down = true;
        app.Vrchat.On("GET", "auth/user/friends", r => down
            ? VRCX.Testing.FakeVrchat.FakeVrchatApi.Error(HttpStatusCode.InternalServerError, "try again")
            : VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(r.QueryValue("offline") == "true"
                ? new System.Text.Json.Nodes.JsonArray(alice.Json.DeepClone())
                : new System.Text.Json.Nodes.JsonArray()));
        var syncs = app.Syncs.Started;

        await app.LoginAsync(sync: false);
        await app.Syncs.WaitAsync(syncs, TimeSpan.FromSeconds(30));

        var account = (await app.GetJsonAsync("/1/accounts")).EnumerateArray().Single();
        await Assert.That(account.GetProperty("sessionValid").GetBoolean()).IsTrue();

        down = false;
        await app.SyncAsync();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("friends"))).EnumerateArray().Single().GetProperty("displayName").GetString()).IsEqualTo("Alice");
    }

    // Friends' bio changes stopped appearing once VRChat left the bio out of its websocket. Opening
    // the friend reads the profile, and the change is logged then.
    [Test, Issue(1906), Issue(1935)]
    public async Task Issue_1906_a_bio_vrchat_no_longer_pushes_is_logged_when_the_friend_is_opened()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_quiet_bio", "Alice", u => u.Bio("old bio"));
        await app.LoginAsync();
        var open = $"/1/users/{alice.Id}?refresh=true&account={app.AccountId}";
        await app.GetJsonAsync(open);

        alice.Bio("new bio");
        var pushed = alice.Json.DeepClone().AsObject();
        pushed["bio"] = "";
        pushed["bioLinks"] = new System.Text.Json.Nodes.JsonArray();
        app.Vrchat.On("GET", $"users/{alice.Id}", _ => VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(pushed.DeepClone()));
        await app.Pipeline.SendAsync("friend-update", new System.Text.Json.Nodes.JsonObject { ["userId"] = alice.Id, ["user"] = pushed.DeepClone() });
        await Assert.That((await app.GetJsonAsync(app.AccountPath("feed?types=Bio"))).GetArrayLength()).IsEqualTo(0);

        app.Time.Advance(TimeSpan.FromHours(1));
        await app.GetJsonAsync(open);

        var change = (await app.GetJsonAsync(app.AccountPath("feed?types=Bio"))).EnumerateArray().Single();
        await Assert.That((change.GetProperty("previousBio").GetString(), change.GetProperty("bio").GetString())).IsEqualTo(("old bio", "new bio"));
    }

    // VRChat moved bios, links and badges to the profile, merged the icons into iconUrl and dropped
    // the avatar images from other users, and all of those went blank. Each is read where it now is,
    // and a new avatar picture still shows in the feed.
    [Test, Issue(1885)]
    public async Task Issue_1885_the_fields_vrchat_moved_are_read_where_they_are_now()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string Before = "https://api.vrchat.cloud/api/1/file/file_before-1885/1/file";
        const string After = "https://api.vrchat.cloud/api/1/file/file_after-1885/1/file";
        var alice = app.Vrchat.Friend("usr_moved", "Alice", u => u.Set("iconUrl", Before));
        foreach (var gone in new[] { "bio", "bioLinks", "currentAvatarImageUrl", "currentAvatarThumbnailImageUrl", "currentAvatarTags" })
            alice.Json.Remove(gone);
        app.Vrchat
            .Json("GET", $"profile/{alice.Id}", """
                {"id":"usr_moved","bio":"from the profile","bioLinks":["https://moved.example"],
                 "badges":[{"badgeId":"bdg_1","badgeName":"Supporter","badgeDescription":"d","badgeImageUrl":"https://assets.vrchat.com/badge.png","hidden":false,"showcased":true,"assignedAt":"2025-01-02T03:04:05Z"}]}
                """)
            .Json("GET", "file/file_before-1885", """{"id":"file_before-1885","ownerId":"usr_maker","name":"Avatar - Old Fit - Image - x","tags":[],"versions":[]}""")
            .Json("GET", "file/file_after-1885", """{"id":"file_after-1885","ownerId":"usr_maker","name":"Avatar - New Fit - Image - x","tags":[],"versions":[]}""");
        await app.LoginAsync();

        var user = await app.GetJsonAsync($"/1/users/{alice.Id}?refresh=true&account={app.AccountId}");
        await Assert.That(user.GetProperty("bio").GetString()).IsEqualTo("from the profile");
        await Assert.That(user.GetProperty("bioLinks")[0].GetString()).IsEqualTo("https://moved.example");
        await Assert.That(user.GetProperty("badges")[0].GetProperty("badgeName").GetString()).IsEqualTo("Supporter");
        await Assert.That(user.GetProperty("iconUrl").GetString()).IsEqualTo(Before);

        alice.Set("iconUrl", After);
        await app.Pipeline.FriendUpdateAsync(alice);

        var change = (await app.GetJsonAsync(app.AccountPath("feed?types=Avatar"))).EnumerateArray().Single();
        await Assert.That(change.GetProperty("avatarName").GetString()).IsEqualTo("New Fit");
    }

    // Users could not see when they had become friends with someone. A friendship made while the
    // server runs carries its date on the user's page; the friends there at first login have none.
    [Test, Issue(1401)]
    public async Task Issue_1401_a_friendship_made_while_the_server_runs_shows_when_it_began()
    {
        await using var app = await VrcxScenario.StartAsync();
        var old = app.Vrchat.Friend("usr_old_friend", "Old");
        app.Vrchat.Friend("usr_older_friend", "Older");
        await app.LoginAsync();
        app.Time.Advance(TimeSpan.FromDays(2));
        var before = app.Time.GetUtcNow();
        var made = app.Vrchat.User("usr_new_friend", "New");
        await app.Pipeline.FriendAddAsync(made);

        async Task<JsonElement[]> FriendLogAsync(string id) =>
            [.. (await app.GetJsonAsync(app.AccountPath($"users/{id}/together"))).GetProperty("friendLog").EnumerateArray()];
        var entry = (await FriendLogAsync(made.Id)).Single();

        await Assert.That(entry.GetProperty("type").GetString()).IsEqualTo("Friend");
        await Assert.That(entry.GetProperty("createdAt").GetDateTimeOffset()).IsBetween(before.AddSeconds(-5), app.Time.GetUtcNow().AddSeconds(5));
        await Assert.That(await FriendLogAsync(old.Id)).IsEmpty();
    }
}
