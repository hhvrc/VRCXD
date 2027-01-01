using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Favorites;
using VRCX.Common.Features.Feed;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Live;

namespace VRCX.API.IntegrationTests.Tests;

// The feed topic on /1/ws (docs/live-topics.md, docs/feed-topic-plan.md): a subscription's snapshot
// is what GET feed lists with no filter (the newest 500 rows), and every source of a feed row or of
// something a row shows (the ingest's presence and change rows, names, friendships, favorites, the
// avatar purge, the import) reaches it as a delta, numbered without gaps, for the account whose
// friends' rows they are only. The topic never asks VRChat for anything.
public sealed class FeedTopicTests
{
    /// <summary>Longer than the coalescing window: a delta that was coming has come by then.</summary>
    private static readonly TimeSpan Quiet = FeedTopic.DefaultCoalesceWindow * 4;

    private const string Club = "wrld_feed_topic_club:1~region(eu)";
    private const string Lounge = "wrld_feed_topic_lounge:2~region(eu)";
    private static readonly DateTimeOffset Base = new(DateTimeOffset.UtcNow.AddHours(-2).Ticks / TimeSpan.TicksPerSecond * TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private static async Task<VrcxScenario> StartAsync()
    {
        var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        return app;
    }

    private static async Task<JsonElement[]> RestAsync(VrcxScenario app, string query = "limit=500") =>
        (await app.GetJsonAsync(app.AccountPath("feed?" + query))).EnumerateArray().ToArray();

    /// <summary>A friend of the owner (a user and an open friendship) with no feed rows yet.</summary>
    private static async Task FriendAsync(VrcxScenario app, string id, string name, string? owner = null, int number = 1)
    {
        await using var db = app.CreateDbContext();
        if (!await db.Users.AnyAsync(u => u.Id == id)) db.Users.Add(new User { Id = id, DisplayName = name });
        db.Friendships.Add(new Friendship { OwnerUserId = owner ?? app.AccountId!, FriendUserId = id, FriendNumber = number, StartedAt = Base, LastConfirmedAt = Base });
        await db.SaveChangesAsync();
    }

    /// <summary>A second account on the server, the way the login stores one.</summary>
    private static async Task AccountAsync(VrcxScenario app, string id)
    {
        await using var db = app.CreateDbContext();
        db.Users.Add(new User { Id = id, DisplayName = id });
        db.Accounts.Add(new Account { UserId = id });
        await db.SaveChangesAsync();
    }

    private static async Task<long> OnlineAsync(VrcxScenario app, string userId, DateTimeOffset at, string location = Club)
    {
        await using var db = app.CreateDbContext();
        var row = new PresenceEvent { UserId = userId, At = at, Kind = PresenceKind.Online, PreviousState = UserState.Offline, Location = location };
        db.PresenceEvents.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task<long> StatusAsync(VrcxScenario app, string userId, DateTimeOffset at, string status = "busy")
    {
        await using var db = app.CreateDbContext();
        var row = new UserStatusChange { UserId = userId, ChangedAt = at, Status = status, PreviousStatus = "active", StatusDescription = "now " + status };
        db.UserStatusChanges.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static async Task<TopicSnapshot> SubscribeAsync(LiveClient live, VrcxScenario app, uint sub = 1) =>
        await live.SubscribeSnapshotAsync(sub, FeedTopic.TopicName, app.AccountId);

    private static string[] Keys(IEnumerable<FeedRow> rows) => rows.Select(r => r.Key).ToArray();

    [Test]
    public async Task The_hello_lists_the_topic_and_the_snapshot_is_what_rest_lists()
    {
        await using var app = await VrcxScenario.StartAsync();
        var club = app.Vrchat.World("wrld_feed_topic_club", "Club");
        var lounge = app.Vrchat.World("wrld_feed_topic_lounge", "Lounge");
        var alice = app.Vrchat.Friend("usr_feed_topic_alice", "Alice", u => u.Bio("old bio").Status("active", "old").Avatar("https://img.test/old.png"));
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "first load");
        await app.Pipeline.FriendOnlineAsync(alice, Club, club);
        await app.Pipeline.FriendLocationAsync(alice, Lounge, lounge);
        alice.Bio("new bio", "https://example.test/link").Status("busy", "new").Avatar("https://img.test/new.png");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "second load");
        await app.Pipeline.FriendOfflineAsync(alice);
        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await app.Jobs.SweepPendingPresenceAsync();
        await using (var db = app.CreateDbContext())
        {
            // The sync stores no avatar change for a fake friend: this is the row the ingest writes when one is seen.
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = Base, ImageUrl = "https://img.test/new.png", PreviousImageUrl = "https://img.test/old.png" });
            db.Favorites.Add(new Favorite { Id = "fvrt_topic", OwnerUserId = app.AccountId!, Type = FavoriteType.Friend, TargetId = alice.Id, GroupName = "group_0", FirstSeenAt = Base, FetchedAt = Base });
            await db.SaveChangesAsync();
        }

        await using var live = await app.ConnectLiveAsync();
        var hello = live.Received.First(m => m.MessageCase == ServerMessage.MessageOneofCase.Hello).Hello;
        await Assert.That(hello.Topics).Contains(FeedTopic.TopicName);
        var snapshot = (await SubscribeAsync(live, app)).Feed;
        var rest = await RestAsync(app);

        await Assert.That(rest.Length).IsGreaterThanOrEqualTo(6);
        await Assert.That(Keys(snapshot.Rows)).IsEquivalentTo(rest.Select(r => r.GetProperty("key").GetString()!), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(snapshot.Rows.Select(r => r.Type).Distinct()).IsEquivalentTo(FeedService.AllTypes);
        foreach (var row in snapshot.Rows)
        {
            var r = rest.Single(x => x.GetProperty("key").GetString() == row.Key);
            string Text(string name) => r.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            await Assert.That(row.RowId).IsEqualTo(r.GetProperty("rowId").GetInt64());
            await Assert.That(row.CreatedAt.ToDateTimeOffset()).IsEqualTo(r.GetProperty("createdAt").GetDateTimeOffset());
            await Assert.That(row.IsFavorite).IsEqualTo(r.GetProperty("isFavorite").GetBoolean());
            await Assert.That(row.IsFavorite).IsTrue();
            await Assert.That(row.DisplayName).IsEqualTo(Text("displayName"));
            await Assert.That((row.Location, row.WorldName, row.PreviousLocation, row.PreviousWorldName)).IsEqualTo((Text("location"), Text("worldName"), Text("previousLocation"), Text("previousWorldName")));
            await Assert.That((row.Status, row.StatusDescription, row.PreviousStatus)).IsEqualTo((Text("status"), Text("statusDescription"), Text("previousStatus")));
            await Assert.That((row.Bio, row.PreviousBio)).IsEqualTo((Text("bio"), Text("previousBio")));
            await Assert.That((row.CurrentAvatarImageUrl, row.PreviousCurrentAvatarImageUrl)).IsEqualTo((Text("currentAvatarImageUrl"), Text("previousCurrentAvatarImageUrl")));
            await Assert.That(row.HasTimeMs).IsEqualTo(r.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Number);
        }
        var bio = snapshot.Rows.Single(r => r.Type == "Bio");
        await Assert.That(bio.BioLinks).IsEquivalentTo(new[] { "https://example.test/link" });
        await Assert.That(snapshot.Rows.Single(r => r.Type == "GPS").PreviousWorldName).IsEqualTo("Club");
    }

    [Test]
    public async Task A_read_by_key_returns_the_rows_the_unfiltered_read_returns_for_those_keys()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        var online = await OnlineAsync(app, "usr_feed_topic_alice", Base);
        var status = await StatusAsync(app, "usr_feed_topic_alice", Base.AddMinutes(1));
        await StatusAsync(app, "usr_feed_topic_alice", Base.AddMinutes(2), "ask me");
        var feed = app.Services.GetRequiredService<FeedService>();

        var all = await feed.QueryAsync(app.AccountId!, new FeedQuery(), CancellationToken.None);
        var keyed = await feed.QueryAsync(app.AccountId!, new FeedQuery { Keys = [$"Online:{online}", $"Status:{status}", "Status:999999", $"GPS:{online}", "Bio:1", "nonsense", "Status:-1"] }, CancellationToken.None);

        // Only the rows asked for that exist as such: a GPS key for an Online event, an unknown id and a malformed key name nothing.
        await Assert.That(keyed.Select(r => r.Key)).IsEquivalentTo(new[] { $"Status:{status}", $"Online:{online}" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var row in keyed)
            await Assert.That(JsonSerializer.Serialize(row)).IsEqualTo(JsonSerializer.Serialize(all.Single(a => a.Key == row.Key)));
        await Assert.That((await feed.QueryAsync(app.AccountId!, new FeedQuery { Keys = [] }, CancellationToken.None)).Count).IsEqualTo(0);
    }

    // The feed did not update on its own, or minutes late. Every change is pushed to the open page as it is stored.
    [Test, Regressions.Issue(402), Regressions.Issue(548), Regressions.Issue(718)]
    public async Task Issue_402_a_presence_move_online_and_offline_and_a_status_bio_and_avatar_change_are_upserts_numbered_without_gaps()
    {
        await using var app = await VrcxScenario.StartAsync();
        var club = app.Vrchat.World("wrld_feed_topic_club", "Club");
        var lounge = app.Vrchat.World("wrld_feed_topic_lounge", "Lounge");
        var alice = app.Vrchat.Friend("usr_feed_topic_alice", "Alice", u => u.Bio("old bio").Status("active", "old").Avatar("https://img.test/old.png"));
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "first load");
        await using var live = await app.ConnectLiveAsync();
        await Assert.That((await SubscribeAsync(live, app)).Feed.Rows).IsEmpty();

        await app.Pipeline.FriendOnlineAsync(alice, Club, club);
        var online = (await live.DeltaAsync(1)).Feed;
        await Assert.That(online.Upserts.Select(r => (r.Type, r.UserId, r.WorldName))).IsEquivalentTo(new[] { ("Online", alice.Id, "Club") });

        await app.Pipeline.FriendLocationAsync(alice, Lounge, lounge);
        var moved = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(moved.Feed.Upserts.Select(r => (r.Type, r.WorldName, r.PreviousWorldName))).IsEquivalentTo(new[] { ("GPS", "Lounge", "Club") });

        alice.Bio("new bio").Status("busy", "new").Avatar("https://img.test/new.png");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "second load");
        var changes = (await live.DeltaAsync(1, d => d.Rev == 4)).Feed.Upserts;
        await Assert.That(changes.Select(r => r.Type).Order()).IsEquivalentTo(new[] { "Bio", "Status" });
        await Assert.That(changes.Single(r => r.Type == "Status").PreviousStatus).IsEqualTo("active");

        await using (var db = app.CreateDbContext())
        {
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = Base, ImageUrl = "https://img.test/new.png", PreviousImageUrl = "https://img.test/old.png" });
            await db.SaveChangesAsync();
        }
        var avatar = (await live.DeltaAsync(1, d => d.Rev == 5)).Feed.Upserts.Single();
        await Assert.That((avatar.Type, avatar.CurrentAvatarImageUrl, avatar.PreviousCurrentAvatarImageUrl)).IsEqualTo(("Avatar", "https://img.test/new.png", "https://img.test/old.png"));

        await app.Pipeline.FriendOfflineAsync(alice);
        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await app.Jobs.SweepPendingPresenceAsync();
        var offline = await live.DeltaAsync(1, d => d.Feed.Upserts.Any(r => r.Type == "Offline"));
        await Assert.That(offline.Feed.Upserts.Single().Location).IsEqualTo(Lounge);

        var revs = live.Deltas(1).Select(d => d.Rev).ToArray();
        await Assert.That(revs).IsEquivalentTo(Enumerable.Range(2, revs.Length).Select(i => (ulong)i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // What the subscriber was sent is what REST lists now.
        await Assert.That((await RestAsync(app)).Length).IsEqualTo(6);
    }

    [Test]
    public async Task A_non_friends_presence_adds_no_row_and_becoming_a_friend_brings_the_stored_rows()
    {
        await using var app = await StartAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = "usr_feed_topic_stranger", DisplayName = "Stranger" });
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();
        await SubscribeAsync(live, app);

        var online = await OnlineAsync(app, "usr_feed_topic_stranger", Base);
        var status = await StatusAsync(app, "usr_feed_topic_stranger", Base.AddMinutes(1));
        await live.AssertNoDeltaAsync(1, Quiet);

        await using (var db = app.CreateDbContext())
        {
            db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = "usr_feed_topic_stranger", FriendNumber = 1, StartedAt = Base, LastConfirmedAt = Base });
            await db.SaveChangesAsync();
        }
        var delta = (await live.DeltaAsync(1)).Feed;
        await Assert.That(Keys(delta.Upserts)).IsEquivalentTo(new[] { $"Status:{status}", $"Online:{online}" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task A_friendship_that_ended_keeps_the_rows_as_rest_does()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        var status = await StatusAsync(app, "usr_feed_topic_alice", Base);
        await using var live = await app.ConnectLiveAsync();
        await SubscribeAsync(live, app);

        await using (var db = app.CreateDbContext())
        {
            (await db.Friendships.SingleAsync()).EndedAt = Base.AddHours(1);
            await db.SaveChangesAsync();
        }

        // The window is read again; its rows did not change, so nothing is sent.
        await live.AssertNoDeltaAsync(1, Quiet);
        await Assert.That((await RestAsync(app)).Select(r => r.GetProperty("key").GetString())).Contains($"Status:{status}");
    }

    [Test]
    public async Task A_display_name_a_world_name_and_a_group_name_changing_send_the_rows_that_show_them_again()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await FriendAsync(app, "usr_feed_topic_bob", "Bob", number: 2);
        const string grouped = "wrld_feed_topic_club:3~group(grp_feed_topic)~groupAccessType(public)~region(eu)";
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.AddRange(new World { Id = "wrld_feed_topic_club", Name = "Club", FirstSeenAt = Base }, new World { Id = "wrld_feed_topic_other", Name = "Other", FirstSeenAt = Base });
            db.Groups.Add(new Group { Id = "grp_feed_topic", Name = "Dancers" });
            db.Instances.AddRange(
                new Instance { Location = Club, WorldId = "wrld_feed_topic_club", InstanceId = "1~region(eu)", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = Base },
                new Instance { Location = grouped, WorldId = "wrld_feed_topic_club", InstanceId = "3~group(grp_feed_topic)~groupAccessType(public)~region(eu)", InstanceName = "3", Type = InstanceAccessType.Group, GroupId = "grp_feed_topic", FirstSeenAt = Base });
            await db.SaveChangesAsync();
            db.PresenceEvents.AddRange(
                new PresenceEvent { UserId = "usr_feed_topic_alice", At = Base, Kind = PresenceKind.Online, PreviousState = UserState.Offline, Location = Club, InstanceLocation = Club },
                new PresenceEvent { UserId = "usr_feed_topic_bob", At = Base.AddMinutes(1), Kind = PresenceKind.Online, PreviousState = UserState.Offline, Location = grouped, InstanceLocation = grouped });
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();
        var snapshot = (await SubscribeAsync(live, app)).Feed;
        var alice = snapshot.Rows.Single(r => r.UserId == "usr_feed_topic_alice");
        var bob = snapshot.Rows.Single(r => r.UserId == "usr_feed_topic_bob");
        await Assert.That((alice.WorldName, bob.GroupName)).IsEqualTo(("Club", "Dancers"));

        await using (var db = app.CreateDbContext())
        {
            (await db.Users.FindAsync("usr_feed_topic_alice"))!.DisplayName = "Alice Renamed";
            await db.SaveChangesAsync();
        }
        var renamed = await live.DeltaAsync(1);
        await Assert.That(renamed.Feed.Upserts.Select(r => (r.Key, r.DisplayName))).IsEquivalentTo(new[] { (alice.Key, "Alice Renamed") });

        await using (var db = app.CreateDbContext())
        {
            (await db.Worlds.FindAsync("wrld_feed_topic_club"))!.Name = "Club Renamed";
            await db.SaveChangesAsync();
        }
        var world = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(world.Feed.Upserts.Select(r => (r.Key, r.WorldName)).Order()).IsEquivalentTo(new[] { (alice.Key, "Club Renamed"), (bob.Key, "Club Renamed") }.Order());

        await using (var db = app.CreateDbContext())
        {
            (await db.Groups.FindAsync("grp_feed_topic"))!.Name = "Dancers United";
            await db.SaveChangesAsync();
        }
        var group = await live.DeltaAsync(1, d => d.Rev == 4);
        await Assert.That(group.Feed.Upserts.Select(r => (r.Key, r.GroupName))).IsEquivalentTo(new[] { (bob.Key, "Dancers United") });

        // A rename of a world nobody's row is at sends nothing.
        await using (var db = app.CreateDbContext())
        {
            (await db.Worlds.FindAsync("wrld_feed_topic_other"))!.Name = "Other Renamed";
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet);
    }

    [Test]
    public async Task A_group_an_instance_gets_later_names_the_rows_at_it()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        const string grouped = "wrld_feed_topic_club:3~group(grp_feed_topic)~groupAccessType(public)~region(eu)";
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_feed_topic_club", Name = "Club", FirstSeenAt = Base });
            db.Groups.Add(new Group { Id = "grp_feed_topic", Name = "Dancers" });
            db.Instances.Add(new Instance { Location = grouped, WorldId = "wrld_feed_topic_club", InstanceId = "3~group(grp_feed_topic)~groupAccessType(public)~region(eu)", InstanceName = "3", Type = InstanceAccessType.Group, FirstSeenAt = Base });
            await db.SaveChangesAsync();
            db.PresenceEvents.Add(new PresenceEvent { UserId = "usr_feed_topic_alice", At = Base, Kind = PresenceKind.Online, PreviousState = UserState.Offline, Location = grouped, InstanceLocation = grouped });
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();
        await Assert.That((await SubscribeAsync(live, app)).Feed.Rows.Single().GroupName).IsEqualTo("");

        await using (var db = app.CreateDbContext())
        {
            (await db.Instances.FindAsync(grouped))!.GroupId = "grp_feed_topic";
            await db.SaveChangesAsync();
        }
        await Assert.That((await live.DeltaAsync(1)).Feed.Upserts.Single().GroupName).IsEqualTo("Dancers");
    }

    [Test]
    public async Task Favorites_changing_resend_the_rows_with_the_flag_whichever_way_they_change()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await FriendAsync(app, "usr_feed_topic_bob", "Bob", number: 2);
        await StatusAsync(app, "usr_feed_topic_alice", Base);
        await StatusAsync(app, "usr_feed_topic_bob", Base.AddMinutes(1));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = (await SubscribeAsync(live, app)).Feed;
        await Assert.That(snapshot.Rows.Any(r => r.IsFavorite)).IsFalse();
        var aliceKey = snapshot.Rows.Single(r => r.UserId == "usr_feed_topic_alice").Key;
        var bobKey = snapshot.Rows.Single(r => r.UserId == "usr_feed_topic_bob").Key;

        // VRChat's favorite, a tracked row.
        await using (var db = app.CreateDbContext())
        {
            db.Favorites.Add(new Favorite { Id = "fvrt_feed_topic", OwnerUserId = app.AccountId!, Type = FavoriteType.Friend, TargetId = "usr_feed_topic_alice", GroupName = "group_0", FirstSeenAt = Base, FetchedAt = Base });
            await db.SaveChangesAsync();
        }
        var added = await live.DeltaAsync(1);
        await Assert.That(added.Feed.Upserts.Select(r => (r.Key, r.IsFavorite))).IsEquivalentTo(new[] { (aliceKey, true) });
        await Assert.That((await RestAsync(app, "vip=true")).Select(r => r.GetProperty("key").GetString()!)).IsEquivalentTo(new[] { aliceKey });

        // A local favorite, then its bulk delete, which no change tracker sees.
        await using (var db = app.CreateDbContext())
        {
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = app.AccountId!, Type = FavoriteType.Friend, GroupName = "mine", TargetId = "usr_feed_topic_bob", CreatedAt = Base });
            await db.SaveChangesAsync();
        }
        await Assert.That((await live.DeltaAsync(1, d => d.Rev == 3)).Feed.Upserts.Select(r => (r.Key, r.IsFavorite))).IsEquivalentTo(new[] { (bobKey, true) });
        await using (var scope = app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<FavoriteActions>().RemoveLocalAsync(app.AccountId!, FavoriteType.Friend, "usr_feed_topic_bob", "mine", CancellationToken.None);
        await Assert.That((await live.DeltaAsync(1, d => d.Rev == 4)).Feed.Upserts.Select(r => (r.Key, r.IsFavorite))).IsEquivalentTo(new[] { (bobKey, false) });

        // The Favorite Friends Groups setting decides who counts: picking a group Alice is not in makes her no favorite.
        await using (var db = app.CreateDbContext())
        {
            var account = await db.Accounts.SingleAsync(a => a.UserId == app.AccountId);
            account.Settings = account.Settings with { FavoriteFriendGroups = ["friend:group_1"] };
            await db.SaveChangesAsync();
        }
        await Assert.That((await live.DeltaAsync(1, d => d.Rev == 5)).Feed.Upserts.Select(r => (r.Key, r.IsFavorite))).IsEquivalentTo(new[] { (aliceKey, false) });

        // A change to another setting changes no row: nothing is sent.
        await using (var db = app.CreateDbContext())
        {
            var account = await db.Accounts.SingleAsync(a => a.UserId == app.AccountId);
            account.Settings = account.Settings with { LastAvatarCleanupAt = Base };
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet);
    }

    [Test]
    public async Task The_avatar_purge_sends_removals_for_the_rows_it_deleted()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await using (var db = app.CreateDbContext())
        {
            db.UserAvatarChanges.AddRange(
                new UserAvatarChange { UserId = "usr_feed_topic_alice", ChangedAt = Base, ImageUrl = "https://img.test/old.png" },
                new UserAvatarChange { UserId = "usr_feed_topic_alice", ChangedAt = Base.AddDays(1), ImageUrl = "https://img.test/new.png" });
            await db.SaveChangesAsync();
        }
        var status = await StatusAsync(app, "usr_feed_topic_alice", Base.AddMinutes(1));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = (await SubscribeAsync(live, app)).Feed;
        var avatars = snapshot.Rows.Where(r => r.Type == "Avatar").Select(r => r.Key).ToArray();
        await Assert.That(avatars.Length).IsEqualTo(2);

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("database/purge-avatar-feed"), new { all = true }), "purge");

        var delta = (await live.DeltaAsync(1)).Feed;
        await Assert.That(delta.RemovedKeys).IsEquivalentTo(avatars);
        await Assert.That(delta.Upserts).IsEmpty();
        await Assert.That((await RestAsync(app)).Select(r => r.GetProperty("key").GetString()!)).IsEquivalentTo(new[] { $"Status:{status}" });

        // A purge that deletes nothing says nothing.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("database/purge-avatar-feed"), new { all = true }), "purge again");
        await live.AssertNoDeltaAsync(1, Quiet);
    }

    [Test]
    public async Task The_import_announcing_rows_it_wrote_in_bulk_has_the_window_read_again()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        var status = await StatusAsync(app, "usr_feed_topic_alice", Base);
        await using var live = await app.ConnectLiveAsync();
        await SubscribeAsync(live, app);

        // Rows written with no change tracker, as the import writes them: nothing is announced by itself.
        await using (var db = app.CreateDbContext())
        {
            await db.UserStatusChanges.ExecuteUpdateAsync(s => s.SetProperty(c => c.Status, "ask me"));
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO user_status_changes (user_id, changed_at, status, previous_status) VALUES ('usr_feed_topic_alice', {0}, 'busy', 'ask me')", Base.AddMinutes(5));
        }
        await live.AssertNoDeltaAsync(1, Quiet);

        app.Services.GetRequiredService<FeedWriter>().HistoryImported();
        var delta = (await live.DeltaAsync(1)).Feed;
        await Assert.That(delta.Upserts.Select(r => (r.Type, r.Status)).Order()).IsEquivalentTo(new[] { ("Status", "ask me"), ("Status", "busy") }.Order());
        await Assert.That(Keys(delta.Upserts)).Contains($"Status:{status}");
    }

    [Test]
    public async Task Another_accounts_subscriber_gets_only_its_own_friends_rows()
    {
        await using var app = await StartAsync();
        await AccountAsync(app, "usr_feed_topic_second");
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await FriendAsync(app, "usr_feed_topic_carol", "Carol", owner: "usr_feed_topic_second");
        await StatusAsync(app, "usr_feed_topic_alice", Base);
        await StatusAsync(app, "usr_feed_topic_carol", Base.AddMinutes(1));
        await using var live = await app.ConnectLiveAsync();
        var mine = (await SubscribeAsync(live, app, 1)).Feed;
        var theirs = (await live.SubscribeSnapshotAsync(2, FeedTopic.TopicName, "usr_feed_topic_second")).Feed;
        await Assert.That(mine.Rows.Select(r => r.UserId)).IsEquivalentTo(new[] { "usr_feed_topic_alice" });
        await Assert.That(theirs.Rows.Select(r => r.UserId)).IsEquivalentTo(new[] { "usr_feed_topic_carol" });

        await StatusAsync(app, "usr_feed_topic_carol", Base.AddMinutes(2), "ask me");
        var delta = (await live.DeltaAsync(2)).Feed;
        await Assert.That(delta.Upserts.Select(r => r.UserId)).IsEquivalentTo(new[] { "usr_feed_topic_carol" });
        await live.AssertNoDeltaAsync(1, Quiet);
    }

    [Test]
    public async Task A_burst_of_changes_in_one_window_is_one_delta_and_the_topic_asks_vrchat_for_nothing()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        app.Services.GetRequiredService<FeedTopic>().CoalesceWindow = TimeSpan.FromSeconds(1);
        app.Vrchat.ClearRequests();
        await using var live = await app.ConnectLiveAsync();
        await SubscribeAsync(live, app);

        var ids = new List<long>();
        for (var i = 0; i < 4; i++) ids.Add(await StatusAsync(app, "usr_feed_topic_alice", Base.AddMinutes(i)));

        var delta = (await live.DeltaAsync(1)).Feed;
        await Assert.That(Keys(delta.Upserts)).IsEquivalentTo(ids.OrderDescending().Select(id => $"Status:{id}"), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await live.AssertNoDeltaAsync(1, TimeSpan.FromSeconds(1.5));
        await Assert.That(live.Deltas(1).Count).IsEqualTo(1);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task A_snapshot_is_the_newest_rows_up_to_the_cap_and_newer_rows_keep_coming_with_no_removal()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < FeedTopic.Cap + 20; i++)
                db.UserStatusChanges.Add(new UserStatusChange { UserId = "usr_feed_topic_alice", ChangedAt = Base.AddSeconds(i), Status = "busy", PreviousStatus = "active", StatusDescription = $"row {i}" });
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();
        var snapshot = (await SubscribeAsync(live, app)).Feed;
        await Assert.That(snapshot.Rows.Count).IsEqualTo(FeedTopic.Cap);
        await Assert.That(snapshot.Rows[0].StatusDescription).IsEqualTo($"row {FeedTopic.Cap + 19}");
        await Assert.That(snapshot.Rows[^1].StatusDescription).IsEqualTo("row 20");

        await StatusAsync(app, "usr_feed_topic_alice", Base.AddHours(1));
        var delta = (await live.DeltaAsync(1)).Feed;
        await Assert.That(delta.Upserts.Count).IsEqualTo(1);
        // The row it pushed past the cap is not removed from the clients' copy; an older row is only on REST.
        await Assert.That(delta.RemovedKeys).IsEmpty();
        await Assert.That((await RestAsync(app, "limit=100000")).Length).IsEqualTo(FeedTopic.Cap + 21);

        // The topic's own copy stays at the cap: another subscriber is sent exactly the cap.
        await using var second = await app.ConnectLiveAsync();
        await Assert.That((await SubscribeAsync(second, app)).Feed.Rows.Count).IsEqualTo(FeedTopic.Cap);
    }

    [Test]
    public async Task After_unsubscribing_nothing_comes_and_a_new_subscription_starts_from_a_fresh_snapshot()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await StatusAsync(app, "usr_feed_topic_alice", Base);
        await using (var first = await app.ConnectLiveAsync())
        {
            await SubscribeAsync(first, app);
            await first.UnsubscribeAsync(1);
            await StatusAsync(app, "usr_feed_topic_alice", Base.AddMinutes(1));
            await first.AssertNoDeltaAsync(1, Quiet);
        }

        // A reconnect: what came while away is in the new snapshot, numbered from the start.
        await using var second = await app.ConnectLiveAsync();
        var snapshot = await SubscribeAsync(second, app);
        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await Assert.That(snapshot.Feed.Rows.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_connection_too_far_behind_has_the_subscription_closed_for_overflow()
    {
        await using var app = await StartAsync();
        await FriendAsync(app, "usr_feed_topic_alice", "Alice");
        await StatusAsync(app, "usr_feed_topic_alice", Base);
        var hub = app.Services.GetRequiredService<TopicHub>();
        await using var live = await app.ConnectLiveAsync();

        hub.MaxQueued = 0;
        await live.SubscribeAsync(1, FeedTopic.TopicName, app.AccountId);
        await Assert.That((await live.ClosedAsync(1)).Reason).IsEqualTo(TopicCloseReason.Overflow);

        hub.MaxQueued = 256;
        await Assert.That((await SubscribeAsync(live, app, 2)).Feed.Rows.Count).IsEqualTo(1);
    }
}
