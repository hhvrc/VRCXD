using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Charts;
using VRCX.Common.Features.Friends;
using VRCX.Common.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// The syncs and the game log handle lists whose length the account decides (friends, groups,
// players in an instance). A query per item made a 300-friend sync ~900 statements; these bound the
// round trips with constants, so a loop that queries per item again fails here.
public sealed class QueryCountTests
{
    [Test]
    public async Task Desktop_status_reads_the_assignment_and_session_once_for_all_tabs()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        // Registry backup and Discord do their own asynchronous settings reads at connection time.
        await using var pc = await app.ConnectDesktopAsync("pc-status", capabilities: [Capability.Launch]);
        await using var live = await app.ConnectLiveAsync();
        var trips = await app.Sql.CountAsync(() => live.SubscribeSnapshotAsync(1, "desktop", app.AccountId));
        await Assert.That(trips).IsLessThanOrEqualTo(3).Because(app.Sql.Describe());
        var second = await app.Sql.CountAsync(() => live.SubscribeSnapshotAsync(2, "desktop", app.AccountId));
        await Assert.That(second).IsEqualTo(1).Because(app.Sql.Describe());
    }

    [Test]
    public async Task The_in_memory_photon_snapshot_only_checks_account_access()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        var trips = await app.Sql.CountAsync(() => live.SubscribeSnapshotAsync(1, "photon", app.AccountId));
        await Assert.That(trips).IsEqualTo(1).Because(app.Sql.Describe());
    }

    private static async Task<List<FakeUser>> SeedFriendsAsync(VrcxScenario app, int count)
    {
        var worlds = Enumerable.Range(0, 5).Select(i => app.Vrchat.World($"wrld_q{i}", $"World {i}")).ToList();
        var friends = new List<FakeUser>();
        for (var i = 0; i < count; i++)
        {
            var k = i;
            friends.Add(app.Vrchat.Friend($"usr_q{i:D4}", $"Friend {i}", u =>
            {
                if (k % 5 == 0) u.OnlineAt($"{worlds[k % worlds.Count].Id}:{100 + k % 7}~region(eu)");
                else if (k % 5 == 1) u.Active();
                else u.Offline();
            }));
        }
        await Task.CompletedTask;
        return friends;
    }

    private static async Task ExpireFriendListAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        await db.Accounts.ExecuteUpdateAsync(s => s.SetProperty(a => a.LastFriendSyncAt, DateTimeOffset.UtcNow.AddHours(-2)));
    }

    [Test]
    public async Task A_page_of_world_and_group_labels_takes_one_read_and_no_refresh()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < 20; i++)
            {
                db.Worlds.Add(new World { Id = $"wrld_{i}", Name = $"World {i}", ThumbnailImageUrl = "thumb" });
                db.Groups.Add(new Group { Id = $"grp_{i}", Name = $"Group {i}", IconUrl = "icon" });
            }
            await db.SaveChangesAsync();
        }
        app.Vrchat.ClearRequests();
        var ids = string.Join(",", Enumerable.Range(0, 20).Select(i => $"wrld_{i},grp_{i}"));
        var trips = await app.Sql.CountAsync(async () =>
        {
            var labels = await app.GetJsonAsync($"/1/locations/labels?ids={ids},wrld_0,grp_missing");
            await Assert.That(labels.GetArrayLength()).IsEqualTo(40);
            await Assert.That(labels.EnumerateArray().Count(l => l.GetProperty("imageUrl").GetString() == "icon")).IsEqualTo(20);
            await Assert.That(labels.EnumerateArray().Count(l => l.GetProperty("imageUrl").GetString() == "thumb")).IsEqualTo(20);
        });
        await Assert.That(trips).IsEqualTo(1).Because(app.Sql.Describe());
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task A_page_of_unknown_world_and_group_labels_is_stored_in_a_fixed_number_of_commands()
    {
        await using var app = await VrcxScenario.StartAsync();
        for (var i = 0; i < 20; i++)
        {
            app.Vrchat.World($"wrld_new{i}", $"World {i}");
            var role = new System.Text.Json.Nodes.JsonObject { ["id"] = $"grol_new{i}", ["groupId"] = $"grp_new{i}", ["name"] = "Member", ["permissions"] = new System.Text.Json.Nodes.JsonArray() };
            app.Vrchat.Group($"grp_new{i}", $"Group {i}").Set("ownerId", $"usr_owner{i}").Set("roles", new System.Text.Json.Nodes.JsonArray(role));
        }
        await app.LoginAsync();
        async Task<int> LabelsAsync(int from, int count)
        {
            var ids = string.Join(",", Enumerable.Range(from, count).Select(i => $"wrld_new{i},grp_new{i}"));
            return await app.Sql.CountAsync(async () =>
            {
                var labels = await app.GetJsonAsync($"/1/locations/labels?ids={ids}&refresh=true&account={app.AccountId}");
                await Assert.That(labels.GetArrayLength()).IsEqualTo(count * 2);
            });
        }

        var one = await LabelsAsync(0, 1);
        // The save is batched, so nineteen of each kind take no more round trips than one.
        await Assert.That(await LabelsAsync(1, 19)).IsLessThanOrEqualTo(one).Because(app.Sql.Describe());
        await Assert.That(one).IsLessThanOrEqualTo(10).Because(app.Sql.Describe());
    }

    [Test]
    public async Task A_mutual_graph_saves_dense_links_in_four_commands_per_twenty_friends()
    {
        await using var app = await VrcxScenario.StartAsync();
        var payload = System.Text.Json.JsonSerializer.Serialize(Enumerable.Range(0, 80)
            .Select(i => new { id = $"usr_node{i}", displayName = $"Node {i}" }));
        for (var i = 0; i < 41; i++)
        {
            app.Vrchat.Friend($"usr_graph{i}", $"Friend {i}");
            app.Vrchat.Json($"users/usr_graph{i}/mutuals/friends?n=100&offset=0", payload);
        }
        var owner = await app.LoginAsync();
        var graph = app.Services.GetRequiredService<MutualGraphService>();
        app.Vrchat.ClearRequests();
        var trips = await app.Sql.CountAsync(async () =>
        {
            await Assert.That(await graph.StartFetchAsync(owner, default)).IsTrue();
            await VrcxScenario.EventuallyAsync(() => !graph.GetStatus(owner).Running);
        });
        await Assert.That(trips).IsLessThanOrEqualTo(1 + 3 * 4).Because(app.Sql.Describe());
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(41);
        var snapshot = await graph.GetSnapshotAsync(owner, default);
        await Assert.That(snapshot.Fetch.LastCompletedAt).IsNotNull();
        await Assert.That(snapshot.Meta.Count).IsEqualTo(41);
        await Assert.That(snapshot.Friends.Values.All(ids => ids.Count == 80)).IsTrue();
        await Assert.That(snapshot.Names["usr_node79"]).IsEqualTo("Node 79");
    }

    [Test]
    public async Task A_hundred_world_favorites_and_their_local_copies_read_only_card_fields_and_group_counts()
    {
        await using var app = await VrcxScenario.StartAsync();
        for (var i = 0; i < 100; i++)
        {
            app.Vrchat.World($"wrld_card{i}", $"World {i}");
            app.Vrchat.Favorite("world", $"wrld_card{i}", $"worlds{i / 50 + 1}");
        }
        var owner = await app.LoginAsync();
        await using var db = app.CreateDbContext();
        for (var i = 0; i < 100; i++)
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = owner, Type = FavoriteType.World, GroupName = "Local", TargetId = $"wrld_card{i}" });
        await db.SaveChangesAsync();
        app.Vrchat.ClearRequests();

        var trips = await app.Sql.CountAsync(async () =>
        {
            var remote = (await app.GetJsonAsync(app.AccountPath("favorites?type=world"))).GetProperty("favorites");
            var local = await app.GetJsonAsync(app.AccountPath("favorites/local?type=world"));
            var groups = await app.GetJsonAsync(app.AccountPath("favorites/local/groups?type=world"));
            var slots = await app.GetJsonAsync(app.AccountPath("favorites/slots?type=world"));
            await Assert.That(remote.GetArrayLength()).IsEqualTo(100);
            await Assert.That(local.GetArrayLength()).IsEqualTo(100);
            await Assert.That(groups[0].GetProperty("count").GetInt32()).IsEqualTo(100);
            await Assert.That(slots[0].GetProperty("count").GetInt32()).IsEqualTo(50);
            foreach (var rows in new[] { remote, local })
                await Assert.That(rows.EnumerateArray().Single(x => x.GetProperty("targetId").GetString() == "wrld_card99").GetProperty("targetName").GetString()).IsEqualTo("World 99");
        });

        await Assert.That(trips).IsLessThanOrEqualTo(10).Because(app.Sql.Describe());
        await Assert.That(app.Sql.Commands.Any(sql => sql.Contains(".description") || sql.Contains(".capacity"))).IsFalse();
        app.Vrchat.AssertCalled("GET", "auth/user/favoritelimits");
    }

    [Test]
    public async Task A_favorite_status_checks_both_lists_in_one_query_for_the_requested_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Favorite("world", "wrld_remote", "worlds1");
        var owner = await app.LoginAsync();
        await using var db = app.CreateDbContext();
        db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = owner, Type = FavoriteType.World, GroupName = "Local", TargetId = "wrld_local" });
        await db.SaveChangesAsync();

        foreach (var (id, expected) in new[] { ("wrld_remote", true), ("wrld_local", true), ("wrld_missing", false) })
        {
            foreach (var account in new[] { owner, "usr_other" })
            {
                var trips = await app.Sql.CountAsync(async () =>
                {
                    var status = await app.GetJsonAsync($"/1/accounts/{account}/favorites/status?targetId={id}");
                    await Assert.That(status.GetBoolean()).IsEqualTo(account == owner && expected);
                });
                await Assert.That(trips).IsEqualTo(1).Because(app.Sql.Describe());
            }
        }
    }

    [Test]
    public async Task A_friend_sync_of_300_friends_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await SeedFriendsAsync(app, 300);
        await app.LoginAsync();
        await ExpireFriendListAsync(app);

        var trips = await app.Sql.CountAsync(() => app.Jobs.FriendSyncAsync());

        await Assert.That(trips).IsLessThanOrEqualTo(MaxFriendSyncTrips).Because(app.Sql.Describe());
    }

    private const int MaxFriendSyncTrips = 16;

    // The 5-minute refresh compares every friend's stored state with VRChat's id lists: one read of
    // the friendships and one of the users who changed, however many friends there are.
    [Test]
    public async Task The_five_minute_refresh_of_300_friends_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friends = await SeedFriendsAsync(app, 300);
        await app.LoginAsync();
        foreach (var friend in friends.Take(150)) friend.Active();

        var trips = await app.Sql.CountAsync(() => app.Jobs.FriendSyncAsync());

        await Assert.That(trips).IsLessThanOrEqualTo(MaxFriendRefreshTrips).Because(app.Sql.Describe());
    }

    private const int MaxFriendRefreshTrips = 12;

    [Test]
    public async Task A_friends_topic_snapshot_of_300_friends_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await SeedFriendsAsync(app, 300);
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();

        var trips = await app.Sql.CountAsync(() => live.SubscribeSnapshotAsync(1, FriendsTopic.TopicName, app.AccountId));

        await Assert.That(trips).IsLessThanOrEqualTo(MaxFriendsSnapshotTrips).Because(app.Sql.Describe());
    }

    private const int MaxFriendsSnapshotTrips = 2;

    [Test]
    public async Task A_large_friend_log_and_one_changed_history_use_bounded_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        var now = app.Time.GetUtcNow();
        var owner = app.AccountId!;
        for (var i = 0; i < 1000; i++)
        {
            var id = $"usr_log_{i}";
            db.Users.Add(new User { Id = id, DisplayName = $"Friend {i}" });
            db.Friendships.Add(new Friendship
            {
                OwnerUserId = owner, FriendUserId = id, FriendNumber = i + 1,
                StartedAt = now.AddMinutes(-2000 + i), LastConfirmedAt = now,
            });
            db.UserDisplayNameChanges.Add(new UserDisplayNameChange
            {
                UserId = id, PreviousDisplayName = $"Before {i}", DisplayName = $"Friend {i}", ChangedAt = now.AddMinutes(-1),
            });
            for (var j = 0; j < 8; j++)
                db.FriendRequestEvents.Add(new FriendRequestEvent
                {
                    OwnerUserId = owner, TargetUserId = id, DisplayName = $"Before {i}",
                    Type = j % 2 == 0 ? "FriendRequest" : "CancelFriendRequest", CreatedAt = now.AddDays(-10 + j),
                });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await using var live = await app.ConnectLiveAsync();
        TopicSnapshot? snapshot = null;
        var trips = await app.Sql.CountAsync(async () => snapshot = await live.SubscribeSnapshotAsync(1, FriendLogTopic.TopicName, owner));
        // Account check, first-sync baseline and the combined history.
        await Assert.That(trips).IsLessThanOrEqualTo(3).Because(app.Sql.Describe());
        await Assert.That(snapshot!.FriendLog.Histories.Count).IsEqualTo(1000);
        await Assert.That(snapshot.FriendLog.Histories.Sum(h => h.Rows.Count)).IsEqualTo(10000);

        TopicDelta? delta = null;
        trips = await app.Sql.CountAsync(async () =>
        {
            db.UserTrustChanges.Add(new UserTrustChange
            {
                UserId = "usr_log_0", PreviousTrustLevel = "Visitor", TrustLevel = "User", ChangedAt = now,
            });
            await db.SaveChangesAsync();
            delta = await live.DeltaAsync(1);
        });
        // One write, the baseline and the changed user's history.
        await Assert.That(trips).IsLessThanOrEqualTo(3).Because(app.Sql.Describe());
        var history = delta!.FriendLog.Upserts.Single();
        await Assert.That(history.UserId).IsEqualTo("usr_log_0");
        await Assert.That(history.Rows.Single(r => r.Type == "Friend").DisplayName).IsEqualTo("Before 0");
        await Assert.That(history.Rows.Single(r => r.Type == "TrustLevel").DisplayName).IsEqualTo("Friend 0");
        await Assert.That(history.Rows.Count).IsEqualTo(11);
    }

    [Test]
    public async Task A_friend_log_snapshot_of_300_requests_reads_the_sources_together()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        db.FriendRequestEvents.AddRange(Enumerable.Range(0, 300).Select(i => new FriendRequestEvent
        {
            OwnerUserId = app.AccountId!, TargetUserId = $"usr_log_{i}", DisplayName = $"Friend {i}",
            Type = "FriendRequest", CreatedAt = app.Time.GetUtcNow(),
        }));
        await db.SaveChangesAsync();
        await using var live = await app.ConnectLiveAsync();
        TopicSnapshot? snapshot = null;
        var trips = await app.Sql.CountAsync(async () => snapshot = await live.SubscribeSnapshotAsync(1, FriendLogTopic.TopicName, app.AccountId));
        await Assert.That(snapshot!.FriendLog.Histories.Count).IsEqualTo(300);
        await Assert.That(trips).IsLessThanOrEqualTo(3).Because(app.Sql.Describe());
    }

    [Test]
    public async Task A_paged_notification_refresh_preloads_senders_and_existing_rows_in_bulk()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        for (var i = 0; i < 201; i++)
            app.Vrchat.Notification("invite", app.Vrchat.User($"usr_q_invite_{i}", $"Sender {i}"));

        var sync = app.Services.GetRequiredService<VRCX.Common.Services.Sync.IAccountSyncService>();
        Task Refresh() => sync.SyncNotificationsAsync(app.AccountId!, CancellationToken.None);
        var first = await app.Sql.CountAsync(Refresh);
        await Assert.That(first).IsLessThanOrEqualTo(15).Because(app.Sql.Describe());
        var again = await app.Sql.CountAsync(Refresh);
        await Assert.That(again).IsLessThanOrEqualTo(15).Because(app.Sql.Describe());
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Notifications.CountAsync()).IsEqualTo(201);
    }

    [Test]
    public async Task A_notifications_topic_snapshot_of_300_notifications_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var sender = app.Vrchat.User("usr_q_sender", "Sender");
        for (var i = 0; i < 300; i++) app.Vrchat.Notification("invite", sender, n => n.Message($"invite {i}"));
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();

        var trips = await app.Sql.CountAsync(() => live.SubscribeSnapshotAsync(1, VRCX.Common.Features.Notifications.NotificationsTopic.TopicName, app.AccountId));

        await Assert.That(trips).IsLessThanOrEqualTo(MaxNotificationsSnapshotTrips).Because(app.Sql.Describe());
    }

    /// <summary>The account check and the one page of rows.</summary>
    private const int MaxNotificationsSnapshotTrips = 2;

    [Test]
    public async Task A_current_instance_topic_snapshot_of_80_players_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        // Stored as the game log stores it, without a desktop app connected: what a connected one
        // sets off in the background would be counted with the snapshot.
        const string location = "wrld_q_instance:1~region(eu)";
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_q_instance", Name = "Full House", FirstSeenAt = at });
            db.Instances.Add(new Instance { Location = location, WorldId = "wrld_q_instance", InstanceId = "1~region(eu)", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = at });
            db.InstanceVisits.Add(new InstanceVisit { UserId = app.AccountId!, InstanceLocation = location, JoinedAt = at, Source = VisitSource.GameLog });
            for (var i = 0; i < 80; i++)
            {
                db.Users.Add(new User { Id = $"usr_q_player{i:D2}", DisplayName = $"Player {i}" });
                db.InstanceVisits.Add(new InstanceVisit { UserId = $"usr_q_player{i:D2}", InstanceLocation = location, JoinedAt = at.AddSeconds(i), Source = VisitSource.GameLog });
                if (i % 4 == 0) db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = $"usr_q_player{i:D2}", FriendNumber = 1000 + i, StartedAt = at, LastConfirmedAt = at });
            }
            foreach (var id in new[] { "grp_shared", "grp_other" })
                db.Groups.Add(new Group { Id = id, Name = id, FirstSeenAt = at });
            void Join(string user, string group, string visibility) =>
                db.GroupMembers.Add(new GroupMember { UserId = user, GroupId = group, Visibility = visibility, FirstSeenAt = at, FetchedAt = at });
            Join(app.AccountId!, "grp_shared", "hidden");
            Join("usr_q_player00", "grp_shared", "friends");
            Join("usr_q_player01", "grp_shared", "friends");
            Join("usr_q_player02", "grp_shared", "hidden");
            Join("usr_q_player03", "grp_other", "visible");
            Join("usr_q_player04", "grp_shared", "visible");
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();

        TopicSnapshot? snapshot = null;
        var trips = await app.Sql.CountAsync(async () => snapshot = await live.SubscribeSnapshotAsync(1, VRCX.Common.Features.GameLog.CurrentInstanceTopic.TopicName, app.AccountId));

        await Assert.That(snapshot!.CurrentInstance.Players.Count).IsEqualTo(81);
        await Assert.That(snapshot.CurrentInstance.Players.Count(p => p.IsFriend)).IsEqualTo(20);
        var listed = snapshot.CurrentInstance.Players.Where(p => p.SharedGroups.Count > 0).ToList();
        await Assert.That(listed.Select(p => p.UserId).ToList()).IsEquivalentTo(["usr_q_player00", "usr_q_player04"]);
        await Assert.That(listed.All(p => p.SharedGroups.Single().Id == "grp_shared")).IsTrue();
        await Assert.That(trips).IsLessThanOrEqualTo(MaxCurrentInstanceSnapshotTrips).Because(app.Sql.Describe());
    }

    [Test]
    public async Task A_game_log_topic_snapshot_of_300_players_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        // Stored as the game log stores it, without a desktop app connected, as above.
        const string location = "wrld_q_log:1~region(eu)";
        var at = DateTimeOffset.UtcNow.AddHours(-1);
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_q_log", Name = "Busy World", FirstSeenAt = at });
            db.Instances.Add(new Instance { Location = location, WorldId = "wrld_q_log", InstanceId = "1~region(eu)", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = at });
            db.InstanceVisits.Add(new InstanceVisit { UserId = app.AccountId!, InstanceLocation = location, JoinedAt = at, Source = VisitSource.GameLog });
            for (var i = 0; i < 300; i++)
            {
                db.Users.Add(new User { Id = $"usr_q_log{i:D3}", DisplayName = $"Player {i}" });
                db.InstanceVisits.Add(new InstanceVisit { UserId = $"usr_q_log{i:D3}", InstanceLocation = location, JoinedAt = at.AddSeconds(i), LeftAt = i % 2 == 0 ? at.AddSeconds(i + 60) : null, Source = VisitSource.GameLog });
                if (i % 10 == 0) db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = $"usr_q_log{i:D3}", FriendNumber = 2000 + i, StartedAt = at, LastConfirmedAt = at });
            }
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();

        TopicSnapshot? snapshot = null;
        var trips = await app.Sql.CountAsync(async () => snapshot = await live.SubscribeSnapshotAsync(1, VRCX.Common.Features.GameLog.GameLogTopic.TopicName, app.AccountId));

        // The account's stay, the 300 joins and the 150 who left.
        await Assert.That(snapshot!.GameLog.Rows.Count).IsEqualTo(451);
        await Assert.That(trips).IsLessThanOrEqualTo(MaxGameLogSnapshotTrips).Because(app.Sql.Describe());
    }

    // What a subscribed account's topic reads for a batch the agent sends: the changed rows by key
    // and the video that plays, each once however many lines the batch has.
    [Test]
    public async Task A_game_log_batch_of_200_rows_reaches_a_subscribed_game_log_topic_in_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-topic-queries", capabilities: GameLogCapabilities);
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());
        await pc.SendLogAsync(GameLog.Location("wrld_q0:910~region(eu)", "World 0").At(start));
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, VRCX.Common.Features.GameLog.GameLogTopic.TopicName, app.AccountId);
        var lines = new List<LogEntry>();
        for (var i = 0; i < 80; i++) lines.Add(GameLog.PlayerJoined($"Guest {i}", $"usr_qtopic{i:D3}").At(start.AddSeconds(1 + i)));
        for (var i = 0; i < 119; i++) lines.Add(GameLog.Event($"Event {i}").At(start.AddSeconds(1 + i)));
        lines.Add(GameLog.VideoPlay("https://example.test/q", "Guest 0").At(start.AddSeconds(200)));

        TopicDelta? delta = null;
        var trips = await app.Sql.CountAsync(async () =>
        {
            await pc.SendLogAsync([.. lines]);
            delta = await live.DeltaAsync(1);
        });

        await Assert.That(delta!.GameLog.Upserts.Count).IsEqualTo(200);
        await Assert.That(delta.GameLog.CurrentVideoPlay.Row.VideoUrl).IsEqualTo("https://example.test/q");
        await Assert.That(trips).IsLessThanOrEqualTo(MaxGameLogTopicBatchTrips).Because(app.Sql.Describe());
    }

    /// <summary>The batch's own writes (<see cref="MaxGameLogBatchTrips"/>), the changed rows by key (one query per kind, the friends, favorites and hidden rows), and the video that plays.</summary>
    private const int MaxGameLogTopicBatchTrips = 25;

    [Test]
    public async Task A_feed_topic_snapshot_of_300_friends_and_over_500_rows_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var feedKeys = await SeedFeedAsync(app, 300);
        await using var live = await app.ConnectLiveAsync();

        TopicSnapshot? snapshot = null;
        var trips = await app.Sql.CountAsync(async () => snapshot = await live.SubscribeSnapshotAsync(1, VRCX.Common.Features.Feed.FeedTopic.TopicName, app.AccountId));

        await Assert.That(snapshot!.Feed.Rows.Count).IsEqualTo(VRCX.Common.Features.Feed.FeedTopic.Cap);
        await Assert.That(feedKeys.Count).IsGreaterThan(VRCX.Common.Features.Feed.FeedTopic.Cap);
        await Assert.That(trips).IsLessThanOrEqualTo(MaxFeedSnapshotTrips).Because(app.Sql.Describe());
    }

    [Test]
    public async Task Searching_a_page_of_recovered_avatar_names_uses_bounded_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await SeedFeedAsync(app, 300);
        await using (var db = app.CreateDbContext())
            await db.UserAvatarChanges.Where(c => c.AvatarName == "Historical").ExecuteUpdateAsync(s => s.SetProperty(c => c.AvatarName, (string?)null));

        var calls = app.Vrchat.Calls.Count;
        var feed = app.Services.GetRequiredService<VRCX.Common.Features.Feed.FeedService>();
        var query = new VRCX.Common.Features.Feed.FeedQuery { Types = ["Avatar"], Search = "Recovered", Limit = 75 };
        IReadOnlyList<VRCX.Common.Features.Feed.FeedEntry> rows = [];
        var trips = await app.Sql.CountAsync(async () => rows = await feed.QueryAsync(app.AccountId!, query, default));

        await Assert.That(rows.Count).IsEqualTo(75);
        await Assert.That(rows.All(row => row.AvatarName == "Recovered")).IsTrue();
        await Assert.That(trips).IsLessThanOrEqualTo(4).Because(app.Sql.Describe());
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(calls);
    }

    [Test]
    public async Task Reading_over_300_feed_rows_by_key_takes_the_queries_of_one_read_not_one_per_row()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var feedKeys = await SeedFeedAsync(app, 300);
        var calls = app.Vrchat.Calls.Count;
        var feed = app.Services.GetRequiredService<VRCX.Common.Features.Feed.FeedService>();

        IReadOnlyList<VRCX.Common.Features.Feed.FeedEntry>? rows = null;
        var trips = await app.Sql.CountAsync(async () => rows = await feed.QueryAsync(app.AccountId!, new VRCX.Common.Features.Feed.FeedQuery { Keys = feedKeys.Where((_, i) => i % 3 == 0).ToList() }, CancellationToken.None));

        await Assert.That(rows!.Count).IsEqualTo((feedKeys.Count + 2) / 3);
        await Assert.That(rows.Select(r => r.Type).Distinct().Count()).IsEqualTo(4);
        var previous = rows.First(r => r.Type == "Avatar");
        await Assert.That(previous.PreviousAvatarName).IsEqualTo("Recovered");
        await Assert.That(previous.PreviousOwnerId).IsEqualTo(app.AccountId);
        await Assert.That(previous.AvatarName).IsEqualTo("Historical");
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(calls);
        await Assert.That(trips).IsLessThanOrEqualTo(MaxFeedSnapshotTrips).Because(app.Sql.Describe());
    }

    /// <summary>
    /// What GET feed reads: the favorite groups setting, one query for each kind of row (presence,
    /// status, bio, avatar) with the friends inside it, the world and group names of the presence
    /// rows (two more when rows have a previous place), which of the rows' users are favorites, and the missing avatar hints,
    /// each once however many rows there are; the account check of the subscription on top. Measured at 8.
    /// </summary>
    private const int MaxFeedSnapshotTrips = 9;

    /// <summary>300 friends with a presence, a status and a bio row each (and an avatar row for a third): over 900 rows. The keys of them all.</summary>
    private static async Task<List<string>> SeedFeedAsync(VrcxScenario app, int friends)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-3);
        await using var db = app.CreateDbContext();
        db.Worlds.Add(new World { Id = "wrld_q_feed", Name = "Feed World", FirstSeenAt = at });
        db.Instances.Add(new Instance { Location = "wrld_q_feed:1~region(eu)", WorldId = "wrld_q_feed", InstanceId = "1~region(eu)", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = at });
        for (var i = 0; i < friends; i++)
        {
            var id = $"usr_q_feed{i:D3}";
            db.Users.Add(new User { Id = id, DisplayName = $"Feeder {i}" });
            db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = id, FriendNumber = 3000 + i, StartedAt = at, LastConfirmedAt = at });
            if (i % 10 == 0) db.Favorites.Add(new Favorite { Id = $"fvrt_q_feed{i:D3}", OwnerUserId = app.AccountId!, Type = FavoriteType.Friend, TargetId = id, GroupName = "group_0", FirstSeenAt = at, FetchedAt = at });
        }
        await db.SaveChangesAsync();
        var keys = new List<string>();
        var presence = new List<PresenceEvent>();
        var status = new List<UserStatusChange>();
        var bio = new List<UserBioChange>();
        db.Avatars.Add(new Avatar { Id = "avtr_known", Name = "Recovered", AuthorId = app.AccountId, ThumbnailImageUrl = "https://img.test/old.png", ImageUrl = "https://img.test/a.png", FirstSeenAt = at });
        var avatar = new List<UserAvatarChange>();
        for (var i = 0; i < friends; i++)
        {
            var id = $"usr_q_feed{i:D3}";
            presence.Add(new PresenceEvent { UserId = id, At = at.AddSeconds(i), Kind = PresenceKind.Online, PreviousState = UserState.Offline, Location = "wrld_q_feed:1~region(eu)", InstanceLocation = "wrld_q_feed:1~region(eu)" });
            status.Add(new UserStatusChange { UserId = id, ChangedAt = at.AddSeconds(i + 1000), Status = "busy", PreviousStatus = "active" });
            bio.Add(new UserBioChange { UserId = id, ChangedAt = at.AddSeconds(i + 2000), Bio = "new", PreviousBio = "old" });
            if (i % 3 == 0) avatar.Add(new UserAvatarChange { UserId = id, ChangedAt = at.AddSeconds(i + 3000), ImageUrl = "https://img.test/a.png", PreviousThumbnailImageUrl = "https://img.test/old.png", AvatarName = "Historical" });
        }
        db.PresenceEvents.AddRange(presence);
        db.UserStatusChanges.AddRange(status);
        db.UserBioChanges.AddRange(bio);
        db.UserAvatarChanges.AddRange(avatar);
        await db.SaveChangesAsync();
        keys.AddRange(presence.Select(p => $"Online:{p.Id}"));
        keys.AddRange(status.Select(c => $"Status:{c.Id}"));
        keys.AddRange(bio.Select(c => $"Bio:{c.Id}"));
        keys.AddRange(avatar.Select(c => $"Avatar:{c.Id}"));
        return keys;
    }

    /// <summary>
    /// The account check, then what GET game-log reads: one query per kind of row (stays, joins,
    /// leaves, videos, portals, events, resource loads), the friends, the favorite groups setting and
    /// the favorites, and the hidden rows, each once however many rows there are; and again for the
    /// one row of the video that plays (the newest Location or VideoPlay), which is the same read
    /// with a limit of one.
    /// </summary>
    private const int MaxGameLogSnapshotTrips = 18;

    /// <summary>
    /// The account check, then what GET player-list reads: the account's stay, the world, the home,
    /// who is in the instance, which of them are friends, and the notes, memos and moderations of
    /// everyone there, each in one query however many players there are.
    /// </summary>
    private const int MaxCurrentInstanceSnapshotTrips = 9;

    [Test]
    public async Task A_full_sync_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var friends = await SeedFriendsAsync(app, 100);
        for (var i = 0; i < 20; i++) app.Vrchat.Member(me.Id, app.Vrchat.Group($"grp_q{i:D2}", $"Group {i}"), representing: i == 0);
        app.Vrchat.FavoriteGroup("world", "worlds1");
        app.Vrchat.FavoriteGroup("avatar", "avatars1");
        for (var i = 0; i < 20; i++)
        {
            app.Vrchat.Favorite("world", app.Vrchat.World($"wrld_fav{i:D2}", $"Fav {i}").Id, "worlds1");
            app.Vrchat.Favorite("avatar", app.Vrchat.Avatar($"avtr_fav{i:D2}", $"Avatar {i}").Id, "avatars1");
        }
        for (var i = 0; i < 30; i++) app.Vrchat.Notification("friendRequest", app.Vrchat.User($"usr_qn{i:D2}", $"Requester {i}"));
        await app.LoginAsync();
        await ExpireFriendListAsync(app);
        // Every group's full record is due again, so that path is counted too.
        await using (var db = app.CreateDbContext())
            await db.Groups.ExecuteUpdateAsync(s => s.SetProperty(g => g.FetchedAt, DateTimeOffset.UtcNow.AddDays(-2)));

        var trips = await app.Sql.CountAsync(() => app.Jobs.FullSyncAsync());

        app.Vrchat.AssertCalled("GET", "groups/grp_q19");

        await Assert.That(trips).IsLessThanOrEqualTo(MaxFullSyncTrips).Because(app.Sql.Describe());
    }

    private const int MaxFullSyncTrips = 45;

    [Test]
    public async Task A_game_log_batch_of_20_joins_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friends = await SeedFriendsAsync(app, 10);
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-queries", capabilities: GameLogCapabilities);
        await pc.SendLogAsync(GameLog.Location("wrld_q0:900~region(eu)", "World 0"));
        var lines = new List<LogEntry>();
        foreach (var f in friends) lines.Add(GameLog.PlayerJoined(f.DisplayName, f.Id));
        for (var i = 0; i < 10; i++) lines.Add(GameLog.PlayerJoined($"Stranger {i}", $"usr_qs{i:D2}"));

        var trips = await app.Sql.CountAsync(() => pc.SendLogAsync(lines.ToArray()));

        await Assert.That(trips).IsLessThanOrEqualTo(MaxGameLogBatchTrips).Because(app.Sql.Describe());
        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.CountAsync(v => v.InstanceLocation == "wrld_q0:900~region(eu)" && v.Source == VisitSource.GameLog && v.LeftAt == null)).IsEqualTo(21);
    }

    // Upstream #1989: two clients' logs in one batch, in two accounts. The settings of both, their
    // stays and their players are read together, so the second log costs no reads of its own.
    [Test]
    public async Task A_game_log_batch_of_two_clients_takes_no_more_queries_than_one_of_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        await SeedFriendsAsync(app, 10);
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-queries-two", capabilities: GameLogCapabilities);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").InFile("a.txt"), GameLog.Location("wrld_q0:901~region(eu)", "World 0").InFile("a.txt"),
            GameLog.UserAuthenticated("usr_q_second", "Second").InFile("b.txt"), GameLog.Location("wrld_q0:902~region(eu)", "World 0").InFile("b.txt"));
        var lines = new List<LogEntry>();
        for (var i = 0; i < 20; i++) lines.Add(GameLog.PlayerJoined($"Stranger {i}", $"usr_qt{i:D2}").InFile(i % 2 == 0 ? "a.txt" : "b.txt"));

        // One more than a batch of one client: the second instance's row.
        var trips = await app.Sql.CountAsync(() => pc.SendLogAsync(lines.ToArray()));

        await Assert.That(trips).IsLessThanOrEqualTo(MaxGameLogBatchTrips + 1).Because(app.Sql.Describe());
        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.CountAsync(v => v.InstanceLocation == "wrld_q0:902~region(eu)" && v.Source == VisitSource.GameLog && v.LeftAt == null)).IsEqualTo(11);
    }

    private const int MaxGameLogBatchTrips = 12;

    // DiscordPresence and MediaSaver read settings in the background after game log batches
    // and sticker spawns. Those reads can land in the next measurement even after the ack.
    private static IEnumerable<Capability> GameLogCapabilities =>
        System.Enum.GetValues<Capability>().Where(c => c is not (Capability.Unspecified or Capability.Discord or Capability.SaveMedia));

    // Events, portals, stickers and avatar changes have no natural key: a resent batch is told
    // apart by counting the rows stored at the same time, which is read once for the batch's time
    // span, not once per line.
    [Test]
    public async Task A_game_log_batch_of_40_events_and_spawns_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-spawn-queries", capabilities: GameLogCapabilities);
        const string here = "wrld_q0:902~region(eu)";
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());
        await pc.SendLogAsync(GameLog.Location(here, "World 0").At(start), GameLog.AvatarChange("Changer", "Avatar start").At(start));
        var lines = new List<LogEntry>();
        for (var i = 0; i < 10; i++)
        {
            var at = start.AddSeconds(1 + i);
            lines.Add(GameLog.Event($"Event {i}").At(at));
            lines.Add(GameLog.PortalSpawn().At(at));
            lines.Add(GameLog.StickerSpawn("usr_qsticker", "Sticky", $"inv_00000000-0000-0000-0000-{i:D12}").At(at));
            lines.Add(GameLog.AvatarChange("Changer", $"Avatar {i}").At(at));
        }

        var trips = await app.Sql.CountAsync(() => pc.SendLogAsync(lines.ToArray()));
        await Assert.That(trips).IsLessThanOrEqualTo(MaxGameLogSpawnBatchTrips).Because(app.Sql.Describe());

        // The same batch again is a resend: it is checked against the rows read up front and stores nothing.
        var again = await app.Sql.CountAsync(() => pc.SendLogAsync(lines.ToArray()));
        await Assert.That(again).IsLessThanOrEqualTo(MaxGameLogSpawnBatchTrips).Because(app.Sql.Describe());
        await using var db = app.CreateDbContext();
        await Assert.That(await db.GameLogEvents.CountAsync(e => e.InstanceLocation == here && e.Kind == "Event")).IsEqualTo(10);
        await Assert.That(await db.GameLogEvents.CountAsync(e => e.InstanceLocation == here && e.Kind == "AvatarChange")).IsEqualTo(10);
        await Assert.That(await db.PortalSpawns.CountAsync(p => p.InstanceLocation == here)).IsEqualTo(10);
        await Assert.That(await db.StickerSpawns.CountAsync(s => s.InstanceLocation == here)).IsEqualTo(10);
    }

    private const int MaxGameLogSpawnBatchTrips = 12;

    // Joining an instance, the Photon stream names every player in it with up to two avatars each.
    // Those are stored in one unit of work whose rows are read up front, not a context and a save
    // per player: the settings, the avatars, the users and the save.
    [Test]
    public async Task A_photon_lobby_join_of_40_players_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friends = await SeedFriendsAsync(app, 10);
        await app.LoginAsync();
        const string here = "wrld_q0:903~region(eu)";
        var ids = friends.Select(f => f.Id).Concat(Enumerable.Range(0, 30).Select(i => $"usr_qp{i:D2}")).ToList();
        string Player(int i) =>
            $$"""{"user":{"id":"{{ids[i]}}","displayName":"Player {{i}}","status":"active","statusDescription":"","currentAvatarImageUrl":"https://api.vrchat.cloud/api/1/file/file_qp{{i}}/1/file","currentAvatarThumbnailImageUrl":"https://api.vrchat.cloud/api/1/image/file_qp{{i}}/1/256"},"avatarDict":{"id":"avtr_qp{{i}}","name":"Avatar {{i}}","authorId":"usr_qauthor{{i % 5}}","releaseStatus":"public"},"favatarDict":{"id":"avtr_qfallback{{i % 3}}","name":"Fallback","authorId":"usr_qauthor0","releaseStatus":"public"},"inVRMode":true,"canModerateInstance":false,"groupOnNameplate":""}""";
        var players = string.Join(",", Enumerable.Range(0, ids.Count).Select(i => $"\"{i + 2}\":{Player(i)}"));
        var json = $$$"""{"type":"OnOperationResponse","OnOperationResponseData":{"OperationCode":226,"Parameters":{"248":{"248":2},"254":1,"249":{{{{players}}}},"252":[{{{string.Join(",", Enumerable.Range(1, ids.Count + 1))}}}]}},"dt":"{{{app.Time.GetUtcNow():O}}}"}""";
        var session = new VRCX.Common.Services.Live.GameLogSession { ClientId = "pc-photon-queries", AccountId = app.AccountId, CurrentInstanceLocation = here, GameRunning = true };
        var photon = app.Services.GetRequiredService<VRCX.Common.Services.Live.Photon.PhotonService>();

        var trips = await app.Sql.CountAsync(() => photon.HandleAsync(session, json, CancellationToken.None));

        await Assert.That(trips).IsLessThanOrEqualTo(MaxPhotonLobbyJoinTrips).Because(app.Sql.Describe());
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Avatars.CountAsync(a => a.Id.StartsWith("avtr_qp"))).IsEqualTo(40);
        await Assert.That(await db.Avatars.CountAsync(a => a.Id.StartsWith("avtr_qfallback"))).IsEqualTo(3);
        await Assert.That(await db.Users.CountAsync(u => ids.Take(10).Contains(u.Id) && u.CurrentAvatarImageUrl!.Contains("file_qp"))).IsEqualTo(10);
    }

    private const int MaxPhotonLobbyJoinTrips = 6;

    // The notification router decides every join of a burst, for the PC's toast, its wrist feed and
    // the webhook, from what it reads once for the whole batch: friends, favorites, moderations,
    // the users and the instance are each one statement, however many players came in.
    [Test]
    [Arguments(8, false)]
    [Arguments(80, false)]
    [Arguments(8, true)]
    [Arguments(80, true)]
    public async Task The_notification_router_decides_a_burst_of_joins_in_a_bounded_number_of_queries(int players, bool customAlarm)
    {
        await using var app = await VrcxScenario.StartAsync();
        var friends = await SeedFriendsAsync(app, 10);
        await app.LoginAsync();
        var settings = System.Text.Json.Nodes.JsonNode.Parse((await app.GetJsonAsync(app.AccountPath("notification-settings"))).GetRawText())!["settings"]!.AsObject();
        settings["desktopToast"] = "Always";
        if (customAlarm)
        {
            settings["notificationAlarmSound"] = "join.wav";
            settings["desktopAlarmPcm"] = "AQIDBA==";
        }
        foreach (var column in settings["channels"]!.AsObject()) column.Value!["OnPlayerJoined"] = "Everyone";
        // Favorite groups of its own on every channel: still the one read of who is in which group.
        settings["favoriteGroups"] = new System.Text.Json.Nodes.JsonObject(settings["channels"]!.AsObject()
            .Select((c, i) => KeyValuePair.Create(c.Key, (System.Text.Json.Nodes.JsonNode?)new System.Text.Json.Nodes.JsonArray($"friend:group_{i}"))));
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsync(app.AccountPath("notification-settings"), System.Net.Http.Json.JsonContent.Create(settings)), "notification settings");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("webhook"), new { enabled = true, format = "plain", url = "https://hooks.test/in/abcd", feedNotifications = true }), "webhook");
        await using var pc = await app.ConnectDesktopAsync("pc-notify-queries", capabilities: GameLogCapabilities);
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location("wrld_q0:901~region(eu)", "World 0"));
        await app.Jobs.NotificationsAsync();
        app.Time.Advance(TimeSpan.FromSeconds(31));
        var lines = new List<LogEntry>();
        foreach (var f in friends.Take(Math.Min(players, 10))) lines.Add(GameLog.PlayerJoined(f.DisplayName, f.Id));
        for (var i = lines.Count; i < players; i++) lines.Add(GameLog.PlayerJoined($"Stranger {i}", $"usr_qn{i:D2}"));
        await pc.SendLogAsync(lines.ToArray());
        var callsBefore = app.Vrchat.Calls.Count;

        IReadOnlyList<VRCX.Common.Features.Notifications.Routing.RoutedNotification> routed = [];
        var trips = await app.Sql.CountAsync(async () => routed = await app.Jobs.NotificationsAsync());

        await Assert.That(routed.Count(r => r.Kind == "OnPlayerJoined" && r.Channels.Contains("desktop") && r.Channels.Contains("wrist") && r.Channels.Contains("webhook"))).IsEqualTo(players);
        // A desktop sound adds one read for the entire batch, only when configured.
        if (customAlarm) await pc.NextAsync(m => m.Action?.ShowNotification?.AlarmPcm.Length == 4, what: "desktop alarm");
        await Assert.That(trips).IsLessThanOrEqualTo(MaxNotificationBatchTrips + (customAlarm ? 1 : 0)).Because(app.Sql.Describe());
        // The alarm column is on for joins too: it is decided from the same reads, and the whole
        // burst sounds it once (playNotyAlarm's two seconds).
        await Assert.That(routed.Count(r => r.Channels.Contains("alarm"))).IsEqualTo(1);
        // And VRChat is not asked about any of them.
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(callsBefore);
    }

    [Test]
    public async Task All_feed_destinations_are_selected_in_one_read()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var calls = app.Vrchat.Calls.Count;
        for (var i = 0; i < 12; i++)
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("webhooks"),
                new { name = $"Target {i}", url = $"https://hooks.test/{i}", enabled = true, feedNotifications = true }), "add webhook");
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = "usr_second", DisplayName = "Second" });
            db.Accounts.Add(new Account { UserId = "usr_second" });
            await db.SaveChangesAsync();
        }
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync("/1/accounts/usr_second/webhooks",
            new { name = "Second", url = "https://hooks.test/0", enabled = true, feedNotifications = true }), "second account");
        var service = app.Services.GetRequiredService<Common.Features.Notifications.Webhooks.AccountWebhooks>();
        var counts = (0, 0);
        var trips = await app.Sql.CountAsync(async () =>
        {
            var selected = await service.CarryingFeedNotificationsAsync([app.AccountId!, "usr_second"], default);
            counts = (selected[app.AccountId!].Count(), selected["usr_second"].Count());
        });
        await Assert.That(trips).IsEqualTo(1);
        await Assert.That(counts).IsEqualTo((12, 1));
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(calls);
    }

    // Thirteen reads for the batch, a lookup and a write for each of the five pictures a batch may
    // fetch for the PC (NotificationRouter.MaxImagesPerBatch), and the webhook's own row and result.
    private const int MaxNotificationBatchTrips = 28;

    // The social aggregates (Common/Features/Activity) rank people, hours and worlds: each is one
    // statement over the stays, events or rows of the period, never a query per person. Seeded
    // with a season of play: 600 own stays with ten players in each, 300 friends with a month of
    // sessions, and the invites, profile changes and mutual links that go with them.
    private static async Task SeedSeasonAsync(VrcxScenario app, DateTimeOffset start)
    {
        var me = app.AccountId!;
        await using var db = app.CreateDbContext();
        db.ChangeTracker.AutoDetectChangesEnabled = false;
        for (var w = 0; w < 20; w++)
        {
            db.Worlds.Add(new World { Id = $"wrld_s{w:D2}", Name = $"Season World {w}", FirstSeenAt = start, UpdatedAt = start });
            db.Instances.Add(new Instance { Location = $"wrld_s{w:D2}:1", WorldId = $"wrld_s{w:D2}", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = start });
        }
        for (var u = 0; u < 600; u++)
        {
            db.Users.Add(new User { Id = $"usr_s{u:D3}", DisplayName = $"Season Player {u}", FirstSeenAt = start, UpdatedAt = start });
            if (u < 300) db.Friendships.Add(new Friendship { OwnerUserId = me, FriendUserId = $"usr_s{u:D3}", FriendNumber = u + 1, StartedAt = start.AddYears(-1), LastConfirmedAt = start });
        }
        // Ten stays a day for 60 days, 50 minutes each, with ten of the players in each.
        for (var s = 0; s < 600; s++)
        {
            var joined = start.AddDays(s / 10).AddHours(8 + s % 10);
            var location = $"wrld_s{s % 20:D2}:1";
            db.InstanceVisits.Add(new InstanceVisit { UserId = me, InstanceLocation = location, JoinedAt = joined, LeftAt = joined.AddMinutes(50), Source = VisitSource.GameLog });
            for (var p = 0; p < 10; p++)
                db.InstanceVisits.Add(new InstanceVisit
                {
                    UserId = $"usr_s{(s * 7 + p * 53) % 600:D3}", InstanceLocation = location,
                    JoinedAt = joined.AddMinutes(p), LeftAt = joined.AddMinutes(20 + p * 3), Source = VisitSource.GameLog,
                });
        }
        // Every friend online for two hours on 20 of the days.
        for (var f = 0; f < 300; f++)
            for (var d = 0; d < 20; d++)
            {
                var online = start.AddDays(d * 3).AddHours((f + d) % 22);
                db.PresenceEvents.Add(new PresenceEvent { UserId = $"usr_s{f:D3}", At = online, Kind = PresenceKind.Online, PreviousState = UserState.Offline });
                db.PresenceEvents.Add(new PresenceEvent { UserId = $"usr_s{f:D3}", At = online.AddHours(2), Kind = PresenceKind.Offline, PreviousState = UserState.Online });
            }
        for (var n = 0; n < 300; n++)
            db.Notifications.Add(new Notification
            {
                Id = $"not_s{n:D3}", OwnerUserId = me, Type = n % 3 == 0 ? "requestInvite" : "invite", Version = 1,
                SenderUserId = $"usr_s{n % 40:D3}", ReceiverUserId = me, CreatedAt = start.AddHours(n * 4), FetchedAt = start,
            });
        for (var c = 0; c < 900; c++)
        {
            var at = start.AddHours(c);
            db.UserStatusChanges.Add(new UserStatusChange { UserId = $"usr_s{c % 300:D3}", ChangedAt = at, Status = "busy", PreviousStatus = "active" });
            if (c % 3 == 0) db.UserAvatarChanges.Add(new UserAvatarChange { UserId = $"usr_s{c % 150:D3}", ChangedAt = at });
        }
        for (var f = 0; f < 300; f++)
        {
            db.MutualGraphMetas.Add(new MutualGraphMeta { OwnerUserId = me, FriendUserId = $"usr_s{f:D3}", LastFetchedAt = start });
            for (var k = 1; k <= 5; k++)
                db.MutualFriendLinks.Add(new MutualFriendLink { OwnerUserId = me, FriendUserId = $"usr_s{f:D3}", MutualUserId = $"usr_s{(f / 30 * 30 + (f + k) % 30):D3}", FetchedAt = start });
        }
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task The_social_aggregates_take_a_bounded_number_of_queries_over_a_season_of_play()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var start = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        await SeedSeasonAsync(app, start);
        var period = "from=2026-04-01T00:00:00Z&to=2026-05-01T00:00:00Z&utcOffsetMinutes=120";

        // Each bound is the account check, the statements of the aggregate, and the one read of
        // since when there is data that the caveats quote.
        var bounds = new (string Path, int Max, string Rows)[]
        {
            ($"social/copresence?{period}", 3, "rows"),
            ($"social/copresence?audience=nonFriends&orderBy=days&worldId=wrld_s03&{period}", 3, "rows"),
            ($"social/fading-friends?{period}", 3, "rows"),
            ($"social/best-time?{period}", 3, "best"),
            ($"social/users/usr_s004/pattern?{period}", 4, "byHour"),
            ($"social/users/usr_s004/companions?{period}", 4, "rows"),
            ($"social/me?{period}", 5, "topWorlds"),
            ($"social/me/timeline?bucket=day&{period}", 3, "rows"),
            ($"social/me/streaks?{period}", 3, "caveats"),
            ($"social/invites?{period}", 2, "rows"),
            ($"social/friend-changes?{period}", 2, "rows"),
            ($"social/recall?name=player%201&world=season&withUserId=usr_s004&{period}", 3, "rows"),
            ("social/circles", 4, "circles"),
            ($"social/summary?{period}", 9, "caveats"),
        };
        foreach (var (path, max, rows) in bounds)
        {
            System.Text.Json.JsonElement result = default;
            var trips = await app.Sql.CountAsync(async () => result = await app.GetJsonAsync(app.AccountPath(path)));

            await Assert.That(trips).IsLessThanOrEqualTo(max).Because(path + ": " + app.Sql.Describe());
            // The seeded season is in every answer, so the bound is of a statement that had work to do.
            await Assert.That(result.GetProperty(rows).GetArrayLength()).IsGreaterThan(0).Because(path);
        }
    }

    [Test]
    public async Task A_status_rule_evaluation_with_80_players_takes_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        // Stored as the game log stores it; the evaluation runs on every join, so it is counted on its own.
        const string location = "wrld_q_rules:1~region(eu)";
        var at = DateTimeOffset.UtcNow.AddMinutes(-10);
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_q_rules", Name = "Full House", FirstSeenAt = at });
            db.Instances.Add(new Instance { Location = location, WorldId = "wrld_q_rules", InstanceId = "1~region(eu)", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = at });
            db.InstanceVisits.Add(new InstanceVisit { UserId = app.AccountId!, InstanceLocation = location, JoinedAt = at, Source = VisitSource.GameLog });
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = app.AccountId!, Type = FavoriteType.World, GroupName = "Chill", TargetId = "wrld_q_rules", CreatedAt = at });
            for (var i = 0; i < 80; i++)
            {
                db.Users.Add(new User { Id = $"usr_q_rule{i:D2}", DisplayName = $"Player {i}" });
                db.InstanceVisits.Add(new InstanceVisit { UserId = $"usr_q_rule{i:D2}", InstanceLocation = location, JoinedAt = at.AddSeconds(i), Source = VisitSource.GameLog });
                if (i % 4 != 0) continue;
                db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = $"usr_q_rule{i:D2}", FriendNumber = 1000 + i, StartedAt = at, LastConfirmedAt = at });
                db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = app.AccountId!, Type = FavoriteType.Friend, GroupName = "Close", TargetId = $"usr_q_rule{i:D2}", CreatedAt = at });
            }
            await db.SaveChangesAsync();
        }
        // Rules that ask about everything the evaluation can read, and whose outcome is a write.
        await StatusAutomationTests.SaveAsync(app, context:
        [
            StatusAutomationTests.Rule("full", "busy", "full house", when: new()
            {
                InInstance = true, InstanceTypes = ["public"], MinPlayers = 81, MaxPlayers = 81, MinFriends = 20, MaxFriends = 20,
                FriendIds = ["usr_q_rule04"], FriendGroups = ["local:Close"], WorldGroups = ["local:Chill"],
            }),
        ]);
        var runner = app.Services.GetRequiredService<VRCX.Common.Features.StatusAutomation.StatusAutomationRunner>();

        VRCX.Common.Features.StatusAutomation.StatusRunResult? written = null;
        var writing = await app.Sql.CountAsync(async () => written = await runner.EvaluateAsync(app.AccountId!, CancellationToken.None));
        await Assert.That(written!.Outcome).IsEqualTo(VRCX.Common.Features.StatusAutomation.StatusRunOutcome.Written);
        await Assert.That(writing).IsLessThanOrEqualTo(MaxStatusRuleWriteTrips).Because(app.Sql.Describe());

        // What every later join costs: the same reads, and nothing to store.
        var again = await app.Sql.CountAsync(() => runner.EvaluateAsync(app.AccountId!, CancellationToken.None));
        await Assert.That(again).IsLessThanOrEqualTo(MaxStatusRuleTrips).Because(app.Sql.Describe());
    }

    /// <summary>
    /// The account with its rules, the account's PCs, what GET player-list reads (eight, each one
    /// query however many players there are), the favorite groups of the friends there and of the
    /// world (two each, VRChat's and the local ones), and the account's own status.
    /// </summary>
    private const int MaxStatusRuleTrips = 15;

    /// <summary>The same, and storing what VRChat answered twice (the look before the write, and the write) with what the rules now hold.</summary>
    private const int MaxStatusRuleWriteTrips = MaxStatusRuleTrips + 12;

    // The sidebar's group instances in 30 groups the server has never seen: their reads from VRChat
    // overlap a few at a time, and their rows are looked up and written in batches, not one by one.
    [Test]
    public async Task The_sidebars_group_instances_in_30_unknown_groups_take_a_bounded_number_of_queries()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var instances = new System.Text.Json.Nodes.JsonArray();
        for (var i = 0; i < 30; i++)
        {
            var group = app.Vrchat.Group($"grp_q{i:D2}", $"Group {i}", g => g.Set("ownerId", $"usr_q_owner{i:D2}"));
            var location = $"wrld_q_side:{i}~group({group.Id})~groupAccessType(public)";
            instances.Add(new System.Text.Json.Nodes.JsonObject { ["id"] = location, ["location"] = location, ["worldId"] = "wrld_q_side", ["instanceId"] = location.Split(':')[1], ["ownerId"] = group.Id, ["n_users"] = 1, ["capacity"] = 16 });
        }
        app.Vrchat.Json($"users/{app.AccountId}/instances/groups", new System.Text.Json.Nodes.JsonObject { ["instances"] = instances }.ToJsonString());

        System.Text.Json.JsonElement list = default;
        var trips = await app.Sql.CountAsync(async () => list = await app.GetJsonAsync(app.AccountPath("group-instances")));

        await Assert.That(list.GetArrayLength()).IsEqualTo(30);
        await Assert.That(trips).IsLessThanOrEqualTo(MaxGroupInstanceTrips).Because(app.Sql.Describe());
    }

    /// <summary>
    /// The stored groups, the unknown ones and their owners loaded in one query each, and the write (four
    /// today), with room for the account's own lookups.
    /// </summary>
    private const int MaxGroupInstanceTrips = 6;

    // What a spoken question reads: a room or a friend list however long takes the same reads.
    [Test]
    public async Task The_voice_reads_take_as_many_queries_for_300_friends_and_a_full_room_as_for_few()
    {
        async Task<(int People, int Online, int Avatars)> TripsAsync(int count)
        {
            await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { EnableMcp = true });
            await SeedFriendsAsync(app, count);
            await app.LoginAsync();
            await using (var db = app.CreateDbContext())
            {
                for (var i = 0; i < count; i++)
                    db.Avatars.Add(new Avatar { Id = $"avtr_q{i}", Name = $"Avatar {i}", AuthorId = app.AccountId, FirstSeenAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync();
            }
            await using var pc = await app.ConnectDesktopAsync("pc-voice", capabilities: GameLogCapabilities);
            await pc.GameRunningAsync(true);
            await pc.SendLogAsync([GameLog.Location("wrld_q0:9~region(eu)", "World 0"), .. Enumerable.Range(0, Math.Min(count, 80)).Select(i => GameLog.PlayerJoined($"Friend {i}", $"usr_q{i:D4}"))]);
            await using var mcp = await app.ConnectMcpAsync();
            async Task<int> CountAsync(string tool, Dictionary<string, object?> arguments, string page)
            {
                System.Text.Json.JsonElement answer = default;
                var trips = await app.Sql.CountAsync(async () => answer = await McpTests.CallAsync(mcp, tool, arguments));
                await Assert.That(answer.GetProperty(page).GetProperty("total").GetInt32()).IsGreaterThan(0).Because(tool);
                return trips;
            }
            return (
                await CountAsync("get_voice_context", new() { ["topic"] = "people" }, "people"),
                await CountAsync("get_voice_context", new() { ["topic"] = "online" }, "friends"),
                await CountAsync("get_my_avatars", [], "avatars"));
        }

        var few = await TripsAsync(10);
        var many = await TripsAsync(300);

        await Assert.That(many).IsEqualTo(few);
        await Assert.That(many.People).IsLessThanOrEqualTo(12);
        await Assert.That(many.Online).IsLessThanOrEqualTo(12); // Adds favorite settings, memberships, shared time and mutual invites.
        await Assert.That(many.Avatars).IsLessThanOrEqualTo(7);
    }
}
