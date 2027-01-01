using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Presence;
using VRCX.Common.Services.Sync;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// Where a friend is, when the pipeline, the friend list and a fetched user disagree or arrive out of
// order: what the event is decides the state, never the user object inside it, and the newest
// report wins.
public sealed class FriendPresenceTests
{
    private const string Home = "wrld_presence_home:1~region(eu)";
    private const string Club = "wrld_presence_club:2~region(eu)";

    private static Task<UserPresence> PresenceAsync(VrcxScenario app, string userId) =>
        app.Services.GetRequiredService<IPresenceCache>().GetAsync(userId, CancellationToken.None);

    private static async Task<List<PresenceEvent>> EventsAsync(VrcxScenario app, string userId)
    {
        await using var db = app.CreateDbContext();
        return await db.PresenceEvents.AsNoTracking().Where(e => e.UserId == userId).OrderBy(e => e.At).ThenBy(e => e.Id).ToListAsync();
    }

    [Test]
    public async Task Doubled_location_tags_preserve_the_last_room_until_arrival_and_end_the_session_offline()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await app.Pipeline.UserLocationAsync(Home);
        var accountId = app.AccountId!;
        var before = (await EventsAsync(app, accountId)).Count;
        await app.Pipeline.UserLocationAsync("traveling:traveling", travelingTo: Club);
        await app.Pipeline.UserLocationAsync("traveling", travelingTo: Club);
        await app.Pipeline.UserLocationAsync(Club);
        await app.Pipeline.UserLocationAsync("offline:offline");
        await app.Pipeline.UserLocationAsync("offline");

        var events = (await EventsAsync(app, accountId)).Skip(before).ToList();
        await Assert.That(events.Count).IsEqualTo(2);
        await Assert.That(events[0].PreviousLocation).IsEqualTo(Home);
        await Assert.That(events[0].Location).IsEqualTo(Club);
        await Assert.That(events[1].Kind).IsEqualTo(PresenceKind.Offline);
        await Assert.That(events[1].Location).IsEqualTo("offline");

        await app.Pipeline.UserLocationAsync(Home);
        await Assert.That((await EventsAsync(app, accountId))[^1].Kind).IsEqualTo(PresenceKind.Online);
    }

    private static IAccountSyncService Sync(VrcxScenario app) => app.Services.GetRequiredService<IAccountSyncService>();

    /// <summary>A friend event whose embedded user says whatever the test wants, as VRChat's does.</summary>
    private static Task SendAsync(VrcxScenario app, string type, FakeUser friend, string embeddedState, string? location = null, string? embeddedLocation = null)
    {
        var user = (JsonObject)friend.Json.DeepClone();
        user["state"] = embeddedState;
        if (embeddedLocation is not null) user["location"] = embeddedLocation;
        var content = new JsonObject { ["userId"] = friend.Id, ["user"] = user, ["platform"] = "standalonewindows" };
        if (location is not null) content["location"] = location;
        return app.Pipeline.SendAsync(type, content);
    }

    // Sorting the list differently must not renumber friends.
    [Test, Regressions.Issue(164)]
    public async Task Issue_164_initial_friend_numbers_follow_the_account_order_and_stay_put_when_that_order_changes()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_number_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_number_bob", "Bob");
        alice.Offline();
        bob.OnlineAt(Home);
        await app.LoginAsync();

        await using var db = app.CreateDbContext();
        var friendships = db.Friendships.Where(f => f.OwnerUserId == app.AccountId);
        var initial = await friendships.ToDictionaryAsync(f => f.FriendUserId, f => f.FriendNumber);
        await Assert.That((initial[alice.Id], initial[bob.Id])).IsEqualTo((1, 2));

        app.Vrchat.Unfriend(alice.Id);
        var carol = app.Vrchat.Friend("usr_number_carol", "Carol");
        app.Vrchat.Friend(alice);
        await Sync(app).SyncFriendsAsync(app.AccountId!, CancellationToken.None);

        var updated = await friendships.ToDictionaryAsync(f => f.FriendUserId, f => f.FriendNumber);
        await Assert.That((updated[alice.Id], updated[bob.Id], updated[carol.Id])).IsEqualTo((1, 2, 3));
    }

    [Test]
    public async Task A_destination_update_in_private_does_not_split_the_stay()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, "private");
        var before = await PresenceAsync(app, alice.Id);
        var count = (await EventsAsync(app, alice.Id)).Count;
        app.Time.Advance(TimeSpan.FromMinutes(4));
        await app.Pipeline.FriendLocationAsync(alice, "private", travelingTo: Club);
        var after = await PresenceAsync(app, alice.Id);
        await Assert.That(after.TravelingToLocation).IsEqualTo(Club);
        await Assert.That(after.LocationSince).IsEqualTo(before.LocationSince);
        await Assert.That((await EventsAsync(app, alice.Id)).Count).IsEqualTo(count);
    }

    [Test]
    public async Task A_move_is_a_move_whatever_state_the_user_inside_the_event_claims()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);
        var onlineSince = (await PresenceAsync(app, alice.Id)).StateSince;

        await SendAsync(app, "friend-location", alice, embeddedState: "offline", location: Club, embeddedLocation: "offline");

        var presence = await PresenceAsync(app, alice.Id);
        await Assert.That((presence.State, presence.Location)).IsEqualTo((UserState.Online, Club));
        await Assert.That(presence.StateSince).IsEqualTo(onlineSince);
        var move = (await EventsAsync(app, alice.Id))[^1];
        await Assert.That((move.Kind, move.PreviousState, move.PreviousLocation)).IsEqualTo((PresenceKind.Location, (UserState?)UserState.Online, Home));
    }

    [Test]
    public async Task Coming_online_is_logged_as_coming_online_when_the_user_inside_already_says_online()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();

        await SendAsync(app, "friend-online", alice, embeddedState: "online", location: Home);

        var online = (await EventsAsync(app, alice.Id))[^1];
        await Assert.That((online.Kind, online.PreviousState)).IsEqualTo((PresenceKind.Online, (UserState?)UserState.Offline));
    }

    [Test]
    public async Task A_friend_going_active_is_held_like_one_going_offline()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);

        await app.Pipeline.FriendActiveAsync(alice);
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Online);
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(0);

        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Active);
        var active = (await EventsAsync(app, alice.Id))[^1];
        await Assert.That((active.Kind, active.PreviousState, active.PreviousLocation)).IsEqualTo((PresenceKind.Active, (UserState?)UserState.Online, Home));
    }

    [Test]
    public async Task A_profile_update_does_not_take_an_online_friend_offline()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);

        await SendAsync(app, "friend-update", alice, embeddedState: "offline");

        var presence = await PresenceAsync(app, alice.Id);
        await Assert.That((presence.State, presence.Location)).IsEqualTo((UserState.Online, Home));
    }

    [Test]
    public async Task A_place_with_no_user_neither_brings_an_offline_friend_back_nor_cancels_a_pending_offline()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_presence_bob", "Bob");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(bob, Home);
        await app.Pipeline.FriendOfflineAsync(bob);

        // Alice is offline: the late place is not believed, and VRChat is asked instead.
        await app.Pipeline.SendAsync("friend-location", new JsonObject { ["userId"] = alice.Id, ["location"] = Club });
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Offline);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}")).IsEqualTo(1);

        // Bob's offline is pending: the place is taken, the offline still happens.
        await app.Pipeline.SendAsync("friend-location", new JsonObject { ["userId"] = bob.Id, ["location"] = Club });
        await Assert.That((await PresenceAsync(app, bob.Id)).Location).IsEqualTo(Club);
        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
        await Assert.That((await PresenceAsync(app, bob.Id)).State).IsEqualTo(UserState.Offline);
    }

    [Test]
    public async Task A_friend_online_nowhere_is_asked_about_once_in_ten_seconds()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        alice.OnlineAt(Club);

        await SendAsync(app, "friend-online", alice, embeddedState: "online", location: "offline");
        await SendAsync(app, "friend-location", alice, embeddedState: "online", location: "offline");

        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}")).IsEqualTo(1);
        var presence = await PresenceAsync(app, alice.Id);
        await Assert.That((presence.State, presence.Location)).IsEqualTo((UserState.Online, Club));

        app.Time.Advance(AccountSyncService.RefetchThrottle + TimeSpan.FromSeconds(1));
        await SendAsync(app, "friend-location", alice, embeddedState: "online", location: "offline");
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}")).IsEqualTo(2);
    }

    [Test]
    public async Task A_friend_list_read_while_the_pipeline_reported_does_not_undo_what_it_reported()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        var dave = app.Vrchat.Friend("usr_presence_dave", "Dave");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);

        // The page VRChat built before Alice moved and Dave unfriended, answered after both.
        var stale = new JsonArray(alice.Json.DeepClone(), dave.Json.DeepClone()).ToJsonString();
        var raced = false;
        app.Vrchat.On("GET", "auth/user/friends", request =>
        {
            if (!raced)
            {
                raced = true;
                app.Pipeline.FriendLocationAsync(alice, Club).GetAwaiter().GetResult();
                app.Pipeline.FriendDeleteAsync(dave).GetAwaiter().GetResult();
            }
            return FakeVrchatApi.Response(System.Net.HttpStatusCode.OK, request.QueryValue("offline") == "true" || request.QueryValue("offset") != "0" ? "[]" : stale);
        });
        await Sync(app).SyncFriendsAsync(app.AccountId!, CancellationToken.None);

        await Assert.That((await PresenceAsync(app, alice.Id)).Location).IsEqualTo(Club);
        await Assert.That((await EventsAsync(app, alice.Id)).Count(e => e.Location == Home)).IsEqualTo(1);
        await using var db = app.CreateDbContext();
        var friendships = await db.Friendships.AsNoTracking().Where(f => f.FriendUserId == dave.Id).ToListAsync();
        await Assert.That(friendships.Count).IsEqualTo(1);
        await Assert.That(friendships[0].EndedAt).IsNotNull();
    }

    [Test]
    public async Task A_friend_the_list_calls_offline_is_held_before_it_is_believed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);

        alice.Offline();
        await Sync(app).SyncFriendsAsync(app.AccountId!, CancellationToken.None);
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Online);

        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Offline);
    }

    [Test]
    public async Task A_friend_traveling_when_the_list_is_read_still_arrives_from_where_they_were()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);

        alice.OnlineAt("traveling");
        await Sync(app).SyncFriendsAsync(app.AccountId!, CancellationToken.None);
        await app.Pipeline.FriendLocationAsync(alice, Club);

        var arrival = (await EventsAsync(app, alice.Id))[^1];
        await Assert.That((arrival.Location, arrival.PreviousLocation)).IsEqualTo((Club, Home));
        await Assert.That(arrival.DurationAtPrevious).IsNotNull();
    }

    [Test]
    public async Task The_five_minute_refresh_notices_a_friend_who_left_or_came_online_unseen()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_presence_bob", "Bob");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);
        var friendPages = app.Vrchat.CountOf("GET", "auth/user/friends");

        // The pipeline was down for both: only VRChat's own lists know.
        alice.Offline();
        bob.OnlineAt(Club);
        await app.Jobs.FriendSyncAsync();

        // Bob is asked about on his own, because the id lists do not say where he is.
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/friends")).IsEqualTo(friendPages);
        var bobNow = await PresenceAsync(app, bob.Id);
        await Assert.That((bobNow.State, bobNow.Location)).IsEqualTo((UserState.Online, Club));
        await Assert.That((await EventsAsync(app, bob.Id))[^1].Kind).IsEqualTo(PresenceKind.Online);

        // Alice's offline waits out the delay like one the pipeline reported.
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Online);
        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Offline);

        // Nothing left to notice: the next refresh asks about nobody.
        await app.Jobs.FriendSyncAsync();
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{bob.Id}")).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", $"users/{alice.Id}")).IsEqualTo(0);
    }

    [Test]
    public async Task Many_friends_online_unseen_are_read_from_the_friend_list_not_one_by_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friends = Enumerable.Range(0, AccountSyncService.ReconcileRefetchLimit + 1)
            .Select(i => app.Vrchat.Friend($"usr_presence_many{i}", $"Friend {i}")).ToList();
        await app.LoginAsync();
        var friendPages = app.Vrchat.CountOf("GET", "auth/user/friends");

        foreach (var friend in friends) friend.OnlineAt(Club);
        await app.Jobs.FriendSyncAsync();

        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/friends")).IsGreaterThan(friendPages);
        foreach (var friend in friends)
        {
            await Assert.That(app.Vrchat.CountOf("GET", $"users/{friend.Id}")).IsEqualTo(0);
            await Assert.That((await PresenceAsync(app, friend.Id)).Location).IsEqualTo(Club);
        }
    }

    [Test]
    public async Task Opening_a_friend_during_their_pending_offline_still_logs_the_offline()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);
        await app.Pipeline.FriendOfflineAsync(alice);

        await Sync(app).RefreshUserAsync(app.AccountId!, alice.Id, CancellationToken.None);
        await Assert.That((await PresenceAsync(app, alice.Id)).State).IsEqualTo(UserState.Online);

        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
        var offline = (await EventsAsync(app, alice.Id))[^1];
        await Assert.That((offline.Kind, offline.PreviousLocation)).IsEqualTo((PresenceKind.Offline, Home));
    }

    // The feed stopped updating after a dropped connection. Recover changes missed while disconnected.
    [Test, Regressions.Issue(126)]
    public async Task Issue_126_a_pipeline_reconnect_reads_the_notifications_and_the_friend_list_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        var friendPages = app.Vrchat.CountOf("GET", "auth/user/friends");
        var notifications = app.Vrchat.CountOf("GET", "auth/user/notifications");

        // What the dead connection never delivered.
        alice.OnlineAt(Club);
        await app.Pipeline.ReconnectedAsync();

        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/friends")).IsGreaterThan(friendPages);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user/notifications")).IsEqualTo(notifications + 2);
        await Assert.That((await PresenceAsync(app, alice.Id)).Location).IsEqualTo(Club);
    }

    [Test]
    public async Task A_user_that_does_not_decode_inside_a_friend_event_still_moves_the_friend()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();

        // A shape the model cannot take: no name where one is required.
        var user = (JsonObject)alice.Json.DeepClone();
        user.Remove("displayName");
        await app.Pipeline.SendAsync("friend-online", new JsonObject { ["userId"] = alice.Id, ["user"] = user, ["location"] = Home, ["platform"] = "standalonewindows" });

        var presence = await PresenceAsync(app, alice.Id);
        await Assert.That((presence.State, presence.Location)).IsEqualTo((UserState.Online, Home));
    }

    [Test]
    public async Task One_friend_row_that_does_not_decode_does_not_fail_the_sync_or_unfriend_them()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_presence_bob", "Bob");
        await app.LoginAsync();

        bob.OnlineAt(Club);
        var broken = (JsonObject)alice.Json.DeepClone();
        broken.Remove("displayName");
        var page = new JsonArray(broken, bob.Json.DeepClone()).ToJsonString();
        app.Vrchat.On("GET", "auth/user/friends", request =>
            FakeVrchatApi.Response(System.Net.HttpStatusCode.OK, request.QueryValue("offline") == "true" || request.QueryValue("offset") != "0" ? "[]" : page));
        await app.SyncAsync();

        await Assert.That((await PresenceAsync(app, bob.Id)).Location).IsEqualTo(Club);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.Friendships.CountAsync(f => f.EndedAt == null)).IsEqualTo(2);
    }

    [Test]
    public async Task What_VRChat_says_about_someone_who_is_not_this_accounts_friend_is_not_their_presence()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_presence_alice", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, Home);

        // The record an account gets of someone it is not friends with: offline, whatever they do.
        var hidden = (JsonObject)alice.Json.DeepClone();
        hidden["isFriend"] = false;
        hidden["state"] = "offline";
        hidden["location"] = "offline";
        app.Vrchat.Json("GET", $"users/{alice.Id}", hidden.ToJsonString());
        await Sync(app).RefreshUserAsync(app.AccountId!, alice.Id, CancellationToken.None);

        app.Time.Advance(PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(0);
        var presence = await PresenceAsync(app, alice.Id);
        await Assert.That((presence.State, presence.Location)).IsEqualTo((UserState.Online, Home));
    }

    // Presence is the user's, but every account that has them as a friend is told of a move at the
    // same moment, each on its own pipeline. Both read the old presence and both stored the move.
    [Test]
    public async Task A_move_two_accounts_are_told_of_at_once_is_logged_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice", u => u.OnlineAt(Home));
        await app.LoginAsync();
        const string other = "usr_presence_other_account";
        var now = DateTimeOffset.UtcNow;
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = other, DisplayName = "Other", FirstSeenAt = now, UpdatedAt = now });
            db.Accounts.Add(new Account { UserId = other, LoggedInAt = now });
            db.Friendships.Add(new Friendship { OwnerUserId = other, FriendUserId = alice.Id, FriendNumber = 1, StartedAt = now, LastConfirmedAt = now });
            await db.SaveChangesAsync();
        }
        var ingestor = app.Services.GetRequiredService<IPipelineIngestor>();
        var before = (await EventsAsync(app, alice.Id)).Count;
        const int moves = 25;

        for (var move = 0; move < moves; move++)
        {
            var location = $"wrld_presence_race:{move}~region(eu)";
            alice.OnlineAt(location);
            var content = new JsonObject { ["userId"] = alice.Id, ["user"] = alice.Json.DeepClone(), ["location"] = location, ["platform"] = "standalonewindows" };
            var frame = new JsonObject { ["type"] = "friend-location", ["content"] = content.ToJsonString() }.ToJsonString();
            // The same frame on both accounts' pipelines, side by side.
            using var start = new Barrier(2);
            await Task.WhenAll(new[] { app.AccountId!, other }.Select(account => Task.Run(async () =>
            {
                var decoded = VRCX.Vrchat.Pipeline.PipelineEvent.Parse(frame);
                start.SignalAndWait();
                await ingestor.HandleAsync(account, decoded, CancellationToken.None);
            })));
        }

        var events = (await EventsAsync(app, alice.Id)).Skip(before).ToList();
        await Assert.That(events.Count).IsEqualTo(moves);
        await Assert.That(events.Select(e => e.Location).Distinct().Count()).IsEqualTo(moves);
        await Assert.That((await PresenceAsync(app, alice.Id)).Location).IsEqualTo($"wrld_presence_race:{moves - 1}~region(eu)");
        // Nobody is left holding or waiting for a lock.
        await Assert.That(app.Services.GetRequiredService<PresenceLocks>().Count).IsEqualTo(0);
    }
}
