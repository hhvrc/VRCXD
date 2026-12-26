using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Charts;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Vrchat.Models;

namespace VRCX.API.IntegrationTests.Tests;

// Hot Worlds' Groups view (upstream #1980 for #1739) and the Player List's shared groups (#1713): the
// groups friends are in or visited, from what a Groups tab, a group's member pages and the friends'
// moves have stored, without a request to VRChat of its own.
public sealed class PopularGroupsTests
{
    /// <summary>Opens the Groups tab of each user, past the short while a dialog's answer is kept.</summary>
    private static async Task OpenGroupsAsync(VrcxScenario app, params string[] userIds)
    {
        app.Time.Advance(TimeSpan.FromHours(1));
        foreach (var id in userIds) await app.Api.GetAsync(app.AccountPath($"users/{id}/groups"));
    }

    private static async Task<(string Id, string Name, int Friends)[]> RankingAsync(VrcxScenario app, string query = "") =>
        (await app.GetJsonAsync(app.AccountPath("popular-groups" + query))).EnumerateArray()
            .Select(g => (g.GetProperty("groupId").GetString()!, g.GetProperty("groupName").GetString()!, g.GetProperty("uniqueFriends").GetInt32())).ToArray();

    private static async Task<string[]> FriendsAsync(VrcxScenario app, string groupId) =>
        (await app.GetJsonAsync(app.AccountPath($"popular-groups/{groupId}/friends"))).EnumerateArray().Select(f => f.GetProperty("displayName").GetString()!).ToArray();

    [Test]
    public async Task An_open_player_list_follows_group_reads_and_removals_without_another_join()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_pg_a", "A");
        var group = app.Vrchat.Group("grp_shared", "Shared");
        app.Vrchat.Member("usr_pg_a", group);
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-shared");
        await pc.SendLogAsync(Testing.Desktop.GameLog.UserAuthenticated(app.AccountId!, "Me"),
            Testing.Desktop.GameLog.Location("wrld_shared:1", "Shared"), Testing.Desktop.GameLog.PlayerJoined("A", "usr_pg_a"));
        await using (var db = app.CreateDbContext())
        {
            var at = app.Time.GetUtcNow();
            db.Groups.Add(new VRCX.Common.VrcxDb.Group { Id = "grp_shared", Name = "Shared", FirstSeenAt = at });
            db.GroupMembers.Add(new VRCX.Common.VrcxDb.GroupMember { GroupId = "grp_shared", UserId = app.AccountId!, FirstSeenAt = at, FetchedAt = at });
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();
        var first = await live.SubscribeSnapshotAsync(1, "current_instance", app.AccountId);
        await Assert.That(first.CurrentInstance.Players.Single(p => p.UserId == "usr_pg_a").SharedGroups.Count).IsEqualTo(0);
        await OpenGroupsAsync(app, "usr_pg_a");
        var added = await live.DeltaAsync(1, d => d.CurrentInstance.Upserts.Any(p => p.UserId == "usr_pg_a" && p.SharedGroups.Count > 0));
        await Assert.That(added.CurrentInstance.Upserts.Single(p => p.UserId == "usr_pg_a").SharedGroups.Single().Id).IsEqualTo("grp_shared");
        app.Vrchat.LeaveGroup("usr_pg_a", "grp_shared");
        await OpenGroupsAsync(app, "usr_pg_a");
        await live.DeltaAsync(1, d => d.CurrentInstance.Upserts.Any(p => p.UserId == "usr_pg_a" && p.SharedGroups.Count == 0));
    }

    [Test]
    public async Task Groups_opened_in_the_dialog_are_ranked_by_current_friends_with_no_request_of_their_own()
    {
        await using var app = await VrcxScenario.StartAsync();
        foreach (var (id, name) in new[] { ("usr_pg_a", "bea"), ("usr_pg_b", "Abe"), ("usr_pg_c", "Cy") }) app.Vrchat.Friend(id, name);
        var big = app.Vrchat.Group("grp_big", "O'Brien's Group");
        var small = app.Vrchat.Group("grp_small", "Small");
        foreach (var id in new[] { "usr_pg_a", "usr_pg_b", "usr_pg_c" }) app.Vrchat.Member(id, big);
        app.Vrchat.Member("usr_pg_a", small);
        app.Vrchat.User("usr_pg_stranger", "Stranger");
        app.Vrchat.Member("usr_pg_stranger", big);
        await app.LoginAsync();
        await Assert.That(await RankingAsync(app)).IsEmpty();
        app.Vrchat.ClearRequests();

        await OpenGroupsAsync(app, "usr_pg_a", "usr_pg_b", "usr_pg_c", "usr_pg_stranger");
        // What the tab asks for with or without the ranking: the list and the represented group.
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(8);

        await Assert.That(await RankingAsync(app)).IsEquivalentTo(new[] { ("grp_big", "O'Brien's Group", 3), ("grp_small", "Small", 1) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That((await RankingAsync(app, "?limit=1")).Length).IsEqualTo(1);
        await Assert.That(await FriendsAsync(app, "grp_big")).IsEquivalentTo(new[] { "Abe", "bea", "Cy" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(8);
        await using var db = app.CreateDbContext();
        // Not a stub, which the stub refresh would ask VRChat for one by one.
        await Assert.That(await db.Groups.AnyAsync(g => g.IsStub)).IsFalse();

        await db.Friendships.Where(f => f.FriendUserId == "usr_pg_c").ExecuteUpdateAsync(s => s.SetProperty(f => f.EndedAt, app.Time.GetUtcNow()));
        await Assert.That((await RankingAsync(app))[0].Friends).IsEqualTo(2);
        await Assert.That(await FriendsAsync(app, "grp_big")).IsEquivalentTo(new[] { "Abe", "bea" });
    }

    [Test]
    public async Task Opening_again_drops_a_group_left_and_keeps_what_was_known_when_the_groups_fail()
    {
        await using var app = await VrcxScenario.StartAsync();
        var groups = new[] { app.Vrchat.Group("grp_one", "One"), app.Vrchat.Group("grp_two", "Two") };
        foreach (var id in new[] { "usr_pg_left", "usr_pg_fails" })
        {
            app.Vrchat.Friend(id, id);
            foreach (var group in groups) app.Vrchat.Member(id, group);
        }
        await app.LoginAsync();
        await OpenGroupsAsync(app, "usr_pg_left", "usr_pg_fails");
        app.Vrchat.LeaveGroup("usr_pg_left", "grp_two");
        app.Vrchat.Status("users/usr_pg_fails/groups", HttpStatusCode.InternalServerError, "{}");

        await OpenGroupsAsync(app, "usr_pg_left", "usr_pg_fails");

        await Assert.That(await RankingAsync(app)).IsEquivalentTo(new[] { ("grp_one", "One", 2), ("grp_two", "Two", 1) });
        await Assert.That(await FriendsAsync(app, "grp_two")).IsEquivalentTo(new[] { "usr_pg_fails" });

        app.Vrchat.Member("usr_pg_left", groups[1]);
        await OpenGroupsAsync(app, "usr_pg_left");
        await Assert.That((await RankingAsync(app)).All(g => g.Friends == 2)).IsTrue();
    }

    [Test]
    public async Task Storing_and_ranking_take_a_fixed_number_of_statements_whatever_the_number_of_groups()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_pg_many", "Many");
        for (var i = 0; i < 100; i++) app.Vrchat.Member("usr_pg_many", app.Vrchat.Group($"grp_many{i}", $"Group {i}"));
        var account = await app.LoginAsync();

        var stored = await app.Sql.CountAsync(() => OpenGroupsAsync(app, "usr_pg_many"));
        // The friendship, the groups, the memberships and the groups left.
        await Assert.That(stored).IsLessThanOrEqualTo(4).Because(app.Sql.Describe());

        var charts = app.Services.GetRequiredService<ChartsService>();
        var ranked = await app.Sql.CountAsync(async () => await Assert.That((await charts.GetPopularGroupsAsync(account, 30, 20, default)).Count).IsEqualTo(20));
        await Assert.That(ranked).IsEqualTo(1).Because(app.Sql.Describe());
    }

    // group_members is shared by the accounts of a server. An account's own sync is the only one
    // that sees the groups it hides, and it tells what the account left by what is stored.
    [Test]
    public async Task A_friend_who_is_an_account_here_keeps_their_own_memberships_and_their_hidden_groups_stay_hidden()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_pg_local", "Local");
        await app.LoginAsync();
        var at = app.Time.GetUtcNow();
        await using (var db = app.CreateDbContext())
        {
            db.Accounts.Add(new Account { UserId = "usr_pg_local", Username = "local" });
            foreach (var (id, visibility) in new[] { ("grp_shown", "visible"), ("grp_hidden", "hidden"), ("grp_unknown", (string?)null) })
            {
                db.Groups.Add(new VRCX.Common.VrcxDb.Group { Id = id, Name = id, FirstSeenAt = at });
                db.GroupMembers.Add(new VRCX.Common.VrcxDb.GroupMember { GroupId = id, UserId = "usr_pg_local", Visibility = visibility, FirstSeenAt = at, FetchedAt = at });
            }
            await db.SaveChangesAsync();
        }

        await OpenGroupsAsync(app, "usr_pg_local");

        await using (var db = app.CreateDbContext())
            await Assert.That(await db.GroupMembers.CountAsync(m => m.UserId == "usr_pg_local" && m.LeftAt == null)).IsEqualTo(3);
        await Assert.That((await RankingAsync(app)).Select(g => g.Id)).IsEquivalentTo(new[] { "grp_shown" });
        await Assert.That(await FriendsAsync(app, "grp_hidden")).IsEmpty();
    }

    // Two accounts can open the same friend at once, and their answers be stored in either order.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_older_answer_does_not_undo_a_newer_one(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        app.Vrchat.Friend("usr_pg_race", "Race");
        await app.LoginAsync();
        var store = app.Services.GetRequiredService<VrchatStore>();
        var now = app.Time.GetUtcNow();
        async Task StoreAsync(int minute, params string[] ids)
        {
            await using var db = app.CreateDbContext();
            await store.SyncShownGroupsAsync(db, app.AccountId!, "usr_pg_race",
                ids.Select(id => new LimitedUserGroup { GroupId = id, MemberVisibility = "visible", Name = id + "\0", Description = "a\0b" }).ToArray(), now.AddMinutes(minute), default);
        }

        await StoreAsync(0, "grp_a");
        await StoreAsync(2, "grp_b");
        await StoreAsync(1, "grp_a");

        await Assert.That(await RankingAsync(app)).IsEquivalentTo(new[] { ("grp_b", "grp_b", 1) });
        await Assert.That((await app.GetJsonAsync("/1/groups/grp_b")).GetProperty("description").GetString()).IsEqualTo("ab");
    }

    private static string Member(string userId, string? visibility, string status = "member") =>
        System.Text.Json.JsonSerializer.Serialize(new { id = "gmem_" + userId, groupId = "grp_found", userId, visibility, membershipStatus = status });

    /// <summary>Opens the group's pop-up, which is what tells the server about the group before its members.</summary>
    private static async Task OpenGroupAsync(VrcxScenario app)
    {
        app.Vrchat.Json("GET", $"users/{app.AccountId}/instances/groups/grp_found", """{"instances":[]}""");
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/details"));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_member_pages_somebody_opens_store_the_visible_memberships_of_known_people_only(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        foreach (var id in new[] { "usr_gd_shown", "usr_gd_friends", "usr_gd_hidden", "usr_gd_unsaid", "usr_gd_invited", "usr_gd_searched", "usr_gd_single" })
            app.Vrchat.Friend(id, id);
        app.Vrchat.Group("grp_found", "Found");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.AddRange(new VRCX.Common.VrcxDb.User { Id = "usr_gd_near", DisplayName = "Near" }, new VRCX.Common.VrcxDb.User { Id = "usr_gd_discreet", DisplayName = "Discreet" });
            await db.SaveChangesAsync();
        }
        app.Vrchat
            .Json("GET", "groups/grp_found/members", $"[{string.Join(',', Member("usr_gd_shown", "visible"), Member("usr_gd_friends", "friends"), Member("usr_gd_hidden", "hidden"),
                Member("usr_gd_unsaid", null), Member("usr_gd_invited", "visible", "invited"), Member("usr_gd_near", "visible"), Member("usr_gd_discreet", "friends"), Member("usr_gd_unknown", "visible"))}]")
            .Json("GET", "groups/grp_found/members/search", $$"""{"results":[{{Member("usr_gd_searched", "visible")}}]}""")
            .Json("GET", "groups/grp_found/members/usr_gd_single", Member("usr_gd_single", "visible"));
        await OpenGroupAsync(app);
        app.Vrchat.ClearRequests();

        var stored = await app.Sql.CountAsync(async () =>
            await Assert.That((await app.GetJsonAsync(app.AccountPath("groups/grp_found/members"))).GetArrayLength()).IsEqualTo(8));
        await Assert.That(stored).IsEqualTo(1).Because(app.Sql.Describe());
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/members/search?query=searched"));
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/members/usr_gd_single"));

        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(3);
        await Assert.That(await RankingAsync(app)).IsEquivalentTo(new[] { ("grp_found", "Found", 4) });
        await Assert.That(await FriendsAsync(app, "grp_found")).IsEquivalentTo(new[] { "usr_gd_friends", "usr_gd_searched", "usr_gd_shown", "usr_gd_single" });
        await using (var db = app.CreateDbContext())
        {
            await Assert.That(await db.GroupMembers.Where(m => m.GroupId == "grp_found").Select(m => m.UserId).ToListAsync())
                .IsEquivalentTo(new[] { "usr_gd_friends", "usr_gd_near", "usr_gd_searched", "usr_gd_shown", "usr_gd_single" });
            await Assert.That(await db.Users.AnyAsync(u => u.Id == "usr_gd_unknown")).IsFalse();
            await Assert.That(await db.Groups.AnyAsync(g => g.IsStub)).IsFalse();
        }

        // Hidden since, or no longer a member: a row there is follows.
        app.Time.Advance(TimeSpan.FromMinutes(1));
        app.Vrchat.Json("GET", "groups/grp_found/members", $"[{Member("usr_gd_shown", "hidden")},{Member("usr_gd_friends", "friends", "banned")}]");
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/members"));
        await Assert.That(await FriendsAsync(app, "grp_found")).IsEquivalentTo(new[] { "usr_gd_searched", "usr_gd_single" });
    }

    [Test]
    public async Task Members_of_a_group_never_seen_are_answered_but_not_stored()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_gd_shown", "Shown");
        await app.LoginAsync();
        app.Vrchat.Json("GET", "groups/grp_found/members", $"[{Member("usr_gd_shown", "visible")}]");

        await Assert.That((await app.GetJsonAsync(app.AccountPath("groups/grp_found/members"))).GetArrayLength()).IsEqualTo(1);

        await using var db = app.CreateDbContext();
        await Assert.That(await db.Groups.AnyAsync(g => g.Id == "grp_found")).IsFalse();
        await Assert.That(await RankingAsync(app)).IsEmpty();
    }

    [Test]
    public async Task A_member_page_marks_a_player_who_is_no_friend_in_the_open_player_list()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_gd_near", "Near");
        app.Vrchat.Group("grp_found", "Found");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-found");
        await pc.SendLogAsync(Testing.Desktop.GameLog.UserAuthenticated(app.AccountId!, "Me"),
            Testing.Desktop.GameLog.Location("wrld_found:1", "Found"), Testing.Desktop.GameLog.PlayerJoined("Near", "usr_gd_near"));
        await OpenGroupAsync(app);
        await JoinAsync(app, "grp_found");
        await using var live = await app.ConnectLiveAsync();
        var first = await live.SubscribeSnapshotAsync(1, "current_instance", app.AccountId);
        await Assert.That(first.CurrentInstance.Players.Single(p => p.UserId == "usr_gd_near").SharedGroups.Count).IsEqualTo(0);

        app.Vrchat.Json("GET", "groups/grp_found/members", $"[{Member("usr_gd_near", "visible")}]");
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/members"));

        var added = await live.DeltaAsync(1, d => d.CurrentInstance.Upserts.Any(p => p.UserId == "usr_gd_near" && p.SharedGroups.Count > 0));
        await Assert.That(added.CurrentInstance.Upserts.Single(p => p.UserId == "usr_gd_near").SharedGroups.Single().Name).IsEqualTo("Found");
    }

    private static async Task JoinAsync(VrcxScenario app, string groupId)
    {
        await using var db = app.CreateDbContext();
        var at = app.Time.GetUtcNow();
        db.GroupMembers.Add(new VRCX.Common.VrcxDb.GroupMember { GroupId = groupId, UserId = app.AccountId!, FirstSeenAt = at, FetchedAt = at });
        await db.SaveChangesAsync();
    }

    // The rows are shared by the accounts of a server: another account in the group may have brought them.
    [Test]
    public async Task A_private_group_is_ranked_only_for_its_members()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_gd_shown", "Shown");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var at = app.Time.GetUtcNow();
            db.Groups.Add(new VRCX.Common.VrcxDb.Group { Id = "grp_private", Name = "Private", Privacy = "private", FirstSeenAt = at });
            db.GroupMembers.Add(new VRCX.Common.VrcxDb.GroupMember { GroupId = "grp_private", UserId = "usr_gd_shown", Visibility = "visible", FirstSeenAt = at, FetchedAt = at });
            await db.SaveChangesAsync();
        }

        await Assert.That(await RankingAsync(app)).IsEmpty();
        await Assert.That(await FriendsAsync(app, "grp_private")).IsEmpty();
        await JoinAsync(app, "grp_private");
        await Assert.That(await RankingAsync(app)).IsEquivalentTo(new[] { ("grp_private", "Private", 1) });
    }

    [Test]
    public async Task Friends_seen_in_a_groups_instances_count_once_and_are_not_called_members()
    {
        await using var app = await VrcxScenario.StartAsync();
        foreach (var id in new[] { "usr_gd_member", "usr_gd_visitor", "usr_gd_gone" }) app.Vrchat.Friend(id, id);
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var now = app.Time.GetUtcNow();
            db.Worlds.Add(new VRCX.Common.VrcxDb.World { Id = "wrld_gd", Name = "World", FirstSeenAt = now });
            db.Groups.AddRange(
                new VRCX.Common.VrcxDb.Group { Id = "grp_open", Name = "Open", FirstSeenAt = now },
                new VRCX.Common.VrcxDb.Group { Id = "grp_closed", Name = "Closed", FirstSeenAt = now });
            string Instance(string number, string groupId, string access)
            {
                var id = $"{number}~group({groupId})~groupAccessType({access})";
                db.Instances.Add(new VRCX.Common.VrcxDb.Instance { Location = "wrld_gd:" + id, WorldId = "wrld_gd", InstanceId = id, InstanceName = number,
                    Type = InstanceAccessType.Group, GroupId = groupId, GroupAccessType = access, FirstSeenAt = now });
                return "wrld_gd:" + id;
            }
            void Visit(string userId, string location, double daysAgo) => db.PresenceEvents.Add(
                new PresenceEvent { UserId = userId, At = now.AddDays(-daysAgo), Kind = PresenceKind.Location, Location = location, InstanceLocation = location });
            var (isPublic, plus, members) = (Instance("1", "grp_open", "public"), Instance("2", "grp_open", "plus"), Instance("3", "grp_closed", "members"));
            Visit("usr_gd_member", isPublic, 1);
            Visit("usr_gd_member", plus, 2);
            Visit("usr_gd_visitor", plus, 20);
            Visit("usr_gd_gone", isPublic, 1);
            Visit("usr_gd_visitor", members, 1);
            db.GroupMembers.Add(new VRCX.Common.VrcxDb.GroupMember { GroupId = "grp_open", UserId = "usr_gd_member", Visibility = "visible", FirstSeenAt = now, FetchedAt = now });
            await db.SaveChangesAsync();
            await db.Friendships.Where(f => f.FriendUserId == "usr_gd_gone").ExecuteUpdateAsync(s => s.SetProperty(f => f.EndedAt, now));
        }
        app.Vrchat.ClearRequests();

        var group = (await app.GetJsonAsync(app.AccountPath("popular-groups"))).EnumerateArray().Single();
        await Assert.That((group.GetProperty("groupId").GetString(), group.GetProperty("uniqueFriends").GetInt32(), group.GetProperty("memberCount").GetInt32(), group.GetProperty("visitCount").GetInt32()))
            .IsEqualTo(("grp_open", 2, 1, 3));
        var friends = (await app.GetJsonAsync(app.AccountPath("popular-groups/grp_open/friends"))).EnumerateArray()
            .Select(f => (f.GetProperty("userId").GetString(), f.GetProperty("isMember").GetBoolean(), f.GetProperty("visitCount").GetInt32())).ToArray();
        await Assert.That(friends).IsEquivalentTo(new[] { ((string?)"usr_gd_member", true, 2), ("usr_gd_visitor", false, 1) });
        // The visit from 20 days ago is out of a week; a membership is not.
        await Assert.That(await RankingAsync(app, "?days=7")).IsEquivalentTo(new[] { ("grp_open", "Open", 1) });

        // VRChat shows where a friend is in a members-only instance only to the group's members.
        await Assert.That(await FriendsAsync(app, "grp_closed")).IsEmpty();
        await JoinAsync(app, "grp_closed");
        await Assert.That(await FriendsAsync(app, "grp_closed")).IsEquivalentTo(new[] { "usr_gd_visitor" });
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    // The Player List's filter is about everybody in the instance, not only friends (#1713).
    [Test]
    public async Task The_groups_tab_of_a_player_who_is_no_friend_marks_them_in_the_open_player_list()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_gc_near", "Near");
        app.Vrchat.Member("usr_gc_near", app.Vrchat.Group("grp_near", "Near Club"));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-near");
        await pc.SendLogAsync(Testing.Desktop.GameLog.UserAuthenticated(app.AccountId!, "Me"),
            Testing.Desktop.GameLog.Location("wrld_near:1", "Near"), Testing.Desktop.GameLog.PlayerJoined("Near", "usr_gc_near"));
        await StoreGroupAsync(app, "grp_near");
        await JoinAsync(app, "grp_near");
        await using var live = await app.ConnectLiveAsync();
        var first = await live.SubscribeSnapshotAsync(1, "current_instance", app.AccountId);
        await Assert.That(first.CurrentInstance.Players.Single(p => p.UserId == "usr_gc_near").SharedGroups.Count).IsEqualTo(0);

        await OpenGroupsAsync(app, "usr_gc_near");

        await live.DeltaAsync(1, d => d.CurrentInstance.Upserts.Any(p => p.UserId == "usr_gc_near" && p.SharedGroups.Any(g => g.Id == "grp_near")));
        // Hot Worlds is about friends only.
        await Assert.That(await RankingAsync(app)).IsEmpty();
    }

    [Test]
    public async Task The_groups_tab_of_somebody_this_server_does_not_know_stores_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_gc_unknown", "Unknown");
        app.Vrchat.Member("usr_gc_unknown", app.Vrchat.Group("grp_unknown", "Unknown"));
        await app.LoginAsync();

        await OpenGroupsAsync(app, "usr_gc_unknown");

        await using var db = app.CreateDbContext();
        await Assert.That(await db.Users.AnyAsync(u => u.Id == "usr_gc_unknown")).IsFalse();
        await Assert.That(await db.Groups.AnyAsync(g => g.Id == "grp_unknown")).IsFalse();
    }

    private static async Task StoreGroupAsync(VrcxScenario app, string groupId, string privacy = "default", DateTimeOffset? fetchedAt = null)
    {
        await using var db = app.CreateDbContext();
        db.Groups.Add(new VRCX.Common.VrcxDb.Group { Id = groupId, Name = groupId, Privacy = privacy, FirstSeenAt = app.Time.GetUtcNow(), FetchedAt = fetchedAt });
        await db.SaveChangesAsync();
    }

    private static async Task<string[]> CurrentGroupsAsync(VrcxScenario app, string userId)
    {
        await using var db = app.CreateDbContext();
        return await db.GroupMembers.Where(m => m.UserId == userId && m.LeftAt == null).OrderBy(m => m.GroupId).Select(m => m.GroupId).ToArrayAsync();
    }

    // Another account of the server may have brought a row this one is not shown: its absence from
    // this account's answer says nothing.
    [Test]
    public async Task An_answer_ends_only_the_memberships_vrchat_would_have_shown_that_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_gc_seen", "Seen");
        await app.LoginAsync();
        await StoreGroupAsync(app, "grp_friends");
        await StoreGroupAsync(app, "grp_hidden");
        await StoreGroupAsync(app, "grp_private", "private");
        await StoreGroupAsync(app, "grp_visible");
        await using (var db = app.CreateDbContext())
        {
            var at = app.Time.GetUtcNow();
            db.Users.Add(new VRCX.Common.VrcxDb.User { Id = "usr_gc_seen", DisplayName = "Seen" });
            foreach (var (group, visibility) in new[] { ("grp_friends", "friends"), ("grp_hidden", "hidden"), ("grp_private", "visible"), ("grp_visible", "visible") })
                db.GroupMembers.Add(new VRCX.Common.VrcxDb.GroupMember { GroupId = group, UserId = "usr_gc_seen", Visibility = visibility, FirstSeenAt = at, FetchedAt = at });
            await db.SaveChangesAsync();
        }

        await OpenGroupsAsync(app, "usr_gc_seen");
        await Assert.That(await CurrentGroupsAsync(app, "usr_gc_seen")).IsEquivalentTo(new[] { "grp_friends", "grp_hidden", "grp_private" });

        await JoinAsync(app, "grp_private");
        await OpenGroupsAsync(app, "usr_gc_seen");
        await Assert.That(await CurrentGroupsAsync(app, "usr_gc_seen")).IsEquivalentTo(new[] { "grp_friends", "grp_hidden" });

        await using (var db = app.CreateDbContext())
        {
            var at = app.Time.GetUtcNow();
            db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = "usr_gc_seen", FriendNumber = 1, StartedAt = at, LastConfirmedAt = at });
            await db.SaveChangesAsync();
        }
        await OpenGroupsAsync(app, "usr_gc_seen");
        await Assert.That(await CurrentGroupsAsync(app, "usr_gc_seen")).IsEquivalentTo(new[] { "grp_hidden" });
    }

    [Test]
    public async Task Members_kicked_banned_or_no_longer_found_stop_counting_with_no_request_of_their_own()
    {
        await using var app = await VrcxScenario.StartAsync();
        string[] all = ["usr_gc_ban", "usr_gc_gone", "usr_gc_kick", "usr_gc_listed", "usr_gc_stays"];
        foreach (var id in all) app.Vrchat.Friend(id, id);
        app.Vrchat.Group("grp_found", "Found");
        await app.LoginAsync();
        app.Vrchat
            .Json("GET", "groups/grp_found/members", $"[{string.Join(',', all.Select(id => Member(id, "visible")))}]")
            .Json("GET", "groups/grp_found/members/usr_gc_gone", "null")
            .Json("DELETE", "groups/grp_found/members/usr_gc_kick", "{}")
            // The ban without its status, which a member list's answer would be read as a member by.
            .Json("POST", "groups/grp_found/bans", Member("usr_gc_ban", "visible", null!))
            .Json("GET", "groups/grp_found/bans", $"[{Member("usr_gc_listed", "visible", "banned")}]");
        await OpenGroupAsync(app);
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/members"));
        await Assert.That(await FriendsAsync(app, "grp_found")).IsEquivalentTo(all);
        app.Time.Advance(TimeSpan.FromMinutes(1));
        app.Vrchat.ClearRequests();

        var kicked = await app.Sql.CountAsync(async () => await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("groups/grp_found/members/usr_gc_kick")), "kick"));
        await Assert.That(kicked).IsEqualTo(1).Because(app.Sql.Describe());
        await Assert.That(await FriendsAsync(app, "grp_found")).IsEquivalentTo(all.Where(id => id != "usr_gc_kick"));
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("groups/grp_found/bans/usr_gc_ban"), null), "ban");
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/bans"));
        await VrcxScenario.EnsureSuccessAsync(await app.Api.GetAsync(app.AccountPath("groups/grp_found/members/usr_gc_gone")), "member");

        await Assert.That(await FriendsAsync(app, "grp_found")).IsEquivalentTo(new[] { "usr_gc_stays" });
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(4);
    }

    [Test]
    public async Task A_member_page_asked_for_before_a_kick_does_not_bring_the_member_back()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_gc_kick", "Kick");
        app.Vrchat.Group("grp_found", "Found");
        await app.LoginAsync();
        app.Vrchat
            .Json("GET", "groups/grp_found/members", $"[{Member("usr_gc_kick", "visible")}]")
            .Json("DELETE", "groups/grp_found/members/usr_gc_kick", "{}");
        await OpenGroupAsync(app);
        await app.GetJsonAsync(app.AccountPath("groups/grp_found/members"));
        await Assert.That(await FriendsAsync(app, "grp_found")).IsEquivalentTo(new[] { "Kick" });
        app.Time.Advance(TimeSpan.FromMinutes(1));
        var held = app.Vrchat.Hold("GET", "groups/grp_found/members");
        var page = app.GetJsonAsync(app.AccountPath("groups/grp_found/members"));
        await held.Arrived;
        app.Time.Advance(TimeSpan.FromSeconds(1));

        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("groups/grp_found/members/usr_gc_kick")), "kick");
        held.Release();
        await page;

        await Assert.That(await FriendsAsync(app, "grp_found")).IsEmpty();
    }

    // A group no account here is in is read in full once, for its name. What a later answer says of it
    // is all there is to tell that it went private since. One an account is in is its sync's to compare.
    [Test]
    public async Task A_later_answer_updates_the_name_and_privacy_of_a_group_no_account_here_is_in()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_gc_friend", "Friend");
        await app.LoginAsync();
        foreach (var id in new[] { "grp_closed", "grp_mine", "grp_renamed" })
        {
            await StoreGroupAsync(app, id, fetchedAt: app.Time.GetUtcNow());
            app.Vrchat.Member("usr_gc_friend", app.Vrchat.Group(id, "New " + id, g => g.Json["privacy"] = id == "grp_closed" ? "private" : "default"));
        }
        await JoinAsync(app, "grp_mine");

        await OpenGroupsAsync(app, "usr_gc_friend");

        await Assert.That(await RankingAsync(app)).IsEquivalentTo(new[] { ("grp_mine", "grp_mine", 1), ("grp_renamed", "New grp_renamed", 1) });
        await Assert.That(await FriendsAsync(app, "grp_closed")).IsEmpty();
    }
}
