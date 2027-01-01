using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Live;
using VRCX.Common.Live.Topics;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VRCX.Testing.Live;

namespace VRCX.API.IntegrationTests.Tests;

// The current_instance topic on /1/ws (docs/live-topics.md): a subscription's snapshot is what GET
// player-list returns, and every way the instance or a row in it changes (the agent's game log, the
// game stopping, the account's own location when no PC game runs, a player's profile, the memo,
// moderations, friendships, the home world) reaches it as a delta, numbered without gaps, for that
// account only.
public sealed class CurrentInstanceTopicTests
{
    private const string Topic = CurrentInstanceTopic.TopicName;
    private const string Here = "wrld_ci_club:1~region(eu)";
    private const string There = "wrld_ci_bar:7~region(eu)";

    /// <summary>Longer than the coalescing window: a delta that was coming has come by then.</summary>
    private static readonly TimeSpan Quiet = CurrentInstanceTopic.DefaultCoalesceWindow * 4;

    private static string Text(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static string[] Texts(JsonElement row, string name) => row.GetProperty(name).EnumerateArray().Select(v => v.GetString()!).ToArray();

    private static DateTimeOffset? Time(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetDateTimeOffset() : null;

    /// <summary>Fails unless the topic's state is, field for field, what GET player-list answers.</summary>
    private static async Task AssertIsRestAsync(CurrentInstanceSnapshot state, JsonElement rest)
    {
        await Assert.That(state.Instance.Location).IsEqualTo(Text(rest, "location"));
        await Assert.That(state.Instance.JoinedAt?.ToDateTimeOffset()).IsEqualTo(Time(rest, "joinedAt"));
        await Assert.That(state.Instance.PcGame).IsEqualTo(rest.GetProperty("pcGame").GetBoolean());
        var hasWorld = rest.TryGetProperty("world", out var world) && world.ValueKind == JsonValueKind.Object;
        await Assert.That(state.Instance.World is not null).IsEqualTo(hasWorld);
        if (hasWorld)
        {
            var w = state.Instance.World!;
            await Assert.That((w.Id, w.Name, w.Description, w.AuthorId, w.AuthorName, w.ImageUrl, w.ThumbnailImageUrl, w.ReleaseStatus, w.IsHome)).IsEqualTo((
                Text(world, "id"), Text(world, "name"), Text(world, "description"), Text(world, "authorId"), Text(world, "authorName"),
                Text(world, "imageUrl"), Text(world, "thumbnailImageUrl"), Text(world, "releaseStatus"), world.GetProperty("isHome").GetBoolean()));
            await Assert.That(w.Tags).IsEquivalentTo(Texts(world, "tags"), TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(w.Platforms).IsEquivalentTo(Texts(world, "platforms"), TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(w.CreatedAt?.ToDateTimeOffset()).IsEqualTo(Time(world, "createdAt"));
            await Assert.That(w.UpdatedAt?.ToDateTimeOffset()).IsEqualTo(Time(world, "updatedAt"));
        }
        var players = rest.GetProperty("players").EnumerateArray().ToArray();
        await Assert.That(state.Players.Select(p => p.UserId)).IsEquivalentTo(players.Select(p => Text(p, "userId")), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var (row, json) in state.Players.Zip(players))
        {
            await Assert.That((row.DisplayName, row.TrustLevel, row.DeveloperType, row.Status, row.StatusDescription, row.ThumbnailImageUrl, row.Note, row.Memo, row.Platform)).IsEqualTo((
                Text(json, "displayName"), Text(json, "trustLevel"), Text(json, "developerType"), Text(json, "status"), Text(json, "statusDescription"),
                Text(json, "thumbnailImageUrl"), Text(json, "note"), Text(json, "memo"), Text(json, "platform")));
            await Assert.That((row.IsFriend, row.IsBlocked, row.IsMuted, row.IsAvatarInteractionDisabled, row.AgeVerified)).IsEqualTo((
                json.GetProperty("isFriend").GetBoolean(), json.GetProperty("isBlocked").GetBoolean(), json.GetProperty("isMuted").GetBoolean(),
                json.GetProperty("isAvatarInteractionDisabled").GetBoolean(), json.GetProperty("ageVerified").GetBoolean()));
            await Assert.That(row.JoinedAt.ToDateTimeOffset()).IsEqualTo(json.GetProperty("joinedAt").GetDateTimeOffset());
            await Assert.That(row.Tags).IsEquivalentTo(Texts(json, "tags"), TUnit.Assertions.Enums.CollectionOrdering.Matching);
            await Assert.That(row.BioLinks).IsEquivalentTo(Texts(json, "bioLinks"), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        }
    }

    /// <summary>The snapshot with the deltas received so far applied, as a client keeps it.</summary>
    private static CurrentInstanceSnapshot Applied(TopicSnapshot snapshot, IEnumerable<TopicDelta> deltas)
    {
        var state = snapshot.CurrentInstance.Clone();
        foreach (var delta in deltas.Select(d => d.CurrentInstance))
        {
            if (delta.Instance is not null) state.Instance = delta.Instance.Clone();
            var rows = state.Players.Where(p => !delta.RemovedUserIds.Contains(p.UserId)).ToDictionary(p => p.UserId);
            foreach (var upsert in delta.Upserts) rows[upsert.UserId] = upsert;
            state.Players.Clear();
            state.Players.AddRange(rows.Values.OrderBy(p => p.JoinedAt.ToDateTimeOffset().ToUnixTimeMilliseconds()).ThenBy(p => p.UserId, StringComparer.Ordinal));
        }
        return state;
    }

    private static StringContent JsonContent(string json) => new(json, System.Text.Encoding.UTF8, "application/json");

    // The account itself belongs in the player list, and each player carries their platform.
    [Test, Regressions.Issue(35), Regressions.Issue(297)]
    public async Task Issue_35_the_hello_lists_the_topic_and_the_snapshot_is_the_player_list_rest_returns()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_ci_alice", "Alice", u => u.OnlineAt(Here).Status("join me", "dancing"));
        var bob = app.Vrchat.User("usr_ci_bob", "Bob");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-snapshot");
        var at = app.Time.GetUtcNow();
        await pc.SendLogAsync(
            GameLog.Location(Here, "Club").At(at),
            GameLog.PlayerJoined("Bob", bob.Id).At(at.AddSeconds(1)),
            GameLog.PlayerJoined("Alice", alice.Id).At(at.AddSeconds(1)));
        await using (var db = app.CreateDbContext())
        {
            var user = await db.Users.FindAsync(bob.Id);
            user!.BioLinks = ["https://example.com/bob"];
            user.LastPlatform = "android";
            await db.SaveChangesAsync();
        }
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsync($"/1/users/{alice.Id}/memo", JsonContent("""{"memo":"met at the club"}""")), "memo");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"moderations/{bob.Id}/mute"), null), "mute");

        await using var live = await app.ConnectLiveAsync();
        var hello = live.Received.First(m => m.MessageCase == ServerMessage.MessageOneofCase.Hello).Hello;
        await Assert.That(hello.Topics).Contains(Topic);

        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        var rest = await app.GetJsonAsync(app.AccountPath("player-list"));

        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await AssertIsRestAsync(snapshot.CurrentInstance, rest);
        // And it is the instance, not an empty answer that happens to match.
        var state = snapshot.CurrentInstance;
        await Assert.That(state.Instance.Location).IsEqualTo(Here);
        await Assert.That(state.Instance.JoinedAt.ToDateTimeOffset()).IsEqualTo(at);
        await Assert.That(state.Instance.World.Name).IsEqualTo("Club");
        // The order they joined, and by id among those who joined together.
        await Assert.That(state.Players.Select(p => p.UserId)).IsEquivalentTo(new[] { app.AccountId!, alice.Id, bob.Id }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var aliceRow = state.Players.Single(p => p.UserId == alice.Id);
        await Assert.That((aliceRow.IsFriend, aliceRow.Memo, aliceRow.StatusDescription)).IsEqualTo((true, "met at the club", "dancing"));
        var bobRow = state.Players.Single(p => p.UserId == bob.Id);
        await Assert.That((bobRow.IsFriend, bobRow.IsMuted)).IsEqualTo((false, true));
        await Assert.That(bobRow.BioLinks).Contains("https://example.com/bob");
        await Assert.That(bobRow.Platform).IsEqualTo("android");
    }

    // The roster follows game log joins and leaves without a manual refresh.
    [Test, Regressions.Issue(196)]
    public async Task Issue_196_the_game_log_entering_an_instance_players_coming_and_going_and_quitting_are_deltas_numbered_one_after_another()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-log");
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Instance.Location).IsEqualTo("");
        await Assert.That(snapshot.CurrentInstance.Instance.World).IsNull();
        await Assert.That(snapshot.CurrentInstance.Players).IsEmpty();

        // One batch: the instance and everyone in it are one delta.
        await pc.SendLogAsync(GameLog.Location(Here, "Club"), GameLog.PlayerJoined("Guest", "usr_ci_guest"));
        var entered = await live.DeltaAsync(1);
        await Assert.That(entered.Rev).IsEqualTo(2ul);
        await Assert.That(entered.CurrentInstance.Instance.Location).IsEqualTo(Here);
        await Assert.That(entered.CurrentInstance.Instance.World.Name).IsEqualTo("Club");
        await Assert.That(entered.CurrentInstance.Upserts.Select(p => p.UserId)).IsEquivalentTo(new[] { app.AccountId!, "usr_ci_guest" });
        await Assert.That(entered.CurrentInstance.RemovedUserIds).IsEmpty();

        // A player joining is their row only: the instance is as before.
        await pc.SendLogAsync(GameLog.PlayerJoined("Late", "usr_ci_late"));
        var joined = await live.DeltaAsync(1);
        await Assert.That(joined.Rev).IsEqualTo(3ul);
        await Assert.That(joined.CurrentInstance.Instance).IsNull();
        await Assert.That(joined.CurrentInstance.Upserts.Select(p => (p.UserId, p.DisplayName))).IsEquivalentTo(new[] { ("usr_ci_late", "Late") });

        await pc.SendLogAsync(GameLog.PlayerLeft("Guest", "usr_ci_guest"));
        var left = await live.DeltaAsync(1);
        await Assert.That(left.Rev).IsEqualTo(4ul);
        await Assert.That(left.CurrentInstance.Instance).IsNull();
        await Assert.That(left.CurrentInstance.Upserts).IsEmpty();
        await Assert.That(left.CurrentInstance.RemovedUserIds).IsEquivalentTo(new[] { "usr_ci_guest" });

        // Another instance: the new one, those who stayed behind removed, the account's own row with its new join time.
        await pc.SendLogAsync(GameLog.Location(There, "Bar"));
        var moved = await live.DeltaAsync(1);
        await Assert.That(moved.Rev).IsEqualTo(5ul);
        await Assert.That(moved.CurrentInstance.Instance.Location).IsEqualTo(There);
        await Assert.That(moved.CurrentInstance.Instance.World.Name).IsEqualTo("Bar");
        await Assert.That(moved.CurrentInstance.RemovedUserIds).IsEquivalentTo(new[] { "usr_ci_late" });
        await Assert.That(moved.CurrentInstance.Upserts.Select(p => p.UserId)).IsEquivalentTo(new[] { app.AccountId! });

        // What a client holds after these is what REST answers now.
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));

        await pc.SendLogAsync(GameLog.Quit());
        var quit = await live.DeltaAsync(1);
        await Assert.That(quit.Rev).IsEqualTo(6ul);
        await Assert.That(quit.CurrentInstance.Instance.Location).IsEqualTo("");
        await Assert.That(quit.CurrentInstance.Instance.World).IsNull();
        await Assert.That(quit.CurrentInstance.RemovedUserIds).IsEquivalentTo(new[] { app.AccountId! });
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
    }

    [Test]
    public async Task The_game_stopping_without_a_quit_line_empties_the_instance()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-stop");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Club"), GameLog.PlayerJoined("Guest", "usr_ci_guest"));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Players.Count).IsEqualTo(2);

        await pc.GameRunningAsync(false);

        var stopped = await live.DeltaAsync(1);
        await Assert.That(stopped.CurrentInstance.Instance.Location).IsEqualTo("");
        await Assert.That(stopped.CurrentInstance.RemovedUserIds).IsEquivalentTo(new[] { app.AccountId!, "usr_ci_guest" });
    }

    // While a PC says the game runs, its log's stay is the instance even after VRChat reports a later
    // move (CurrentLocations). The PC going away, and coming back to say the game runs, change which
    // one it is with nothing written, and each is a delta.
    [Test]
    public async Task The_pc_going_away_and_the_game_running_again_switch_between_its_stay_and_a_later_vrchat_move()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var pc = await app.ConnectDesktopAsync("pc-ci-running");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Club").At(app.Time.GetUtcNow()));
        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(There);
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Instance.Location).IsEqualTo(Here);

        await pc.DisposeAsync();
        await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.Location == There);
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));

        await using var back = await app.ConnectDesktopAsync("pc-ci-running");
        await back.GameRunningAsync(true);
        await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.Location == Here);
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
    }

    // The sidebar's Same Instance group counts the players of the game log's stay, which GET
    // game/instance answers and the account's own VRChat location is no part of: the instance says
    // which of the two it shows.
    [Test]
    public async Task The_instance_says_whether_it_is_the_game_logs_stay_or_the_location_vrchat_reports()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var pc = await app.ConnectDesktopAsync("pc-ci-source");
        await pc.GameRunningAsync(true);
        var at = app.Time.GetUtcNow();
        await pc.SendLogAsync(GameLog.Location(Here, "Club").At(at), GameLog.PlayerJoined("Guest", "usr_ci_guest").At(at.AddSeconds(1)));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);

        // The game log's stay: the players are the log's, and GET game/instance names the same ones besides the account.
        await Assert.That(snapshot.CurrentInstance.Instance.PcGame).IsTrue();
        var game = await app.GetJsonAsync(app.AccountPath("game/instance"));
        await Assert.That(Text(game, "location")).IsEqualTo(snapshot.CurrentInstance.Instance.Location);
        await Assert.That(Texts(game, "playerIds")).IsEquivalentTo(snapshot.CurrentInstance.Players.Select(p => p.UserId).Where(id => id != app.AccountId));
        await AssertIsRestAsync(snapshot.CurrentInstance, await app.GetJsonAsync(app.AccountPath("player-list")));

        // The PC goes away and VRChat says the account moved on: not the game log's any more.
        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(There);
        await pc.DisposeAsync();
        var vrchat = await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.Location == There);
        await Assert.That(vrchat.CurrentInstance.Instance.PcGame).IsFalse();
        await Assert.That(vrchat.CurrentInstance.Instance.Location).IsEqualTo(There);
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
        await Assert.That(Text(await app.GetJsonAsync(app.AccountPath("game/instance")), "location")).IsEqualTo("");

        // The PC comes back saying the game runs: the stay again.
        await using var back = await app.ConnectDesktopAsync("pc-ci-source");
        await back.GameRunningAsync(true);
        var stay = await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.Location == Here);
        await Assert.That(stay.CurrentInstance.Instance.PcGame).IsTrue();
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
    }

    // The current world should still appear when only the account reports its location.
    [Test, Regressions.Issue(94)]
    public async Task Issue_94_without_a_pc_game_the_accounts_own_location_from_vrchat_is_the_instance()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Instance.Location).IsEqualTo("");

        await app.Pipeline.UserLocationAsync(Here);
        var entered = await live.DeltaAsync(1);
        await Assert.That(entered.Rev).IsEqualTo(2ul);
        await Assert.That(entered.CurrentInstance.Instance.Location).IsEqualTo(Here);
        await Assert.That(entered.CurrentInstance.Instance.PcGame).IsFalse();
        // VRChat's location starts a stay of the game log's too (the original's Quest support), which
        // is no PC game: GET game/instance has no location, and says the same.
        await Assert.That(Text(await app.GetJsonAsync(app.AccountPath("game/instance")), "location")).IsEqualTo("");
        await Assert.That(entered.CurrentInstance.Upserts.Select(p => p.UserId)).IsEquivalentTo(new[] { app.AccountId! });

        await app.Pipeline.UserLocationAsync(There);
        var moved = await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.Location == There);
        await Assert.That(moved.CurrentInstance.Upserts.Select(p => p.UserId)).IsEquivalentTo(new[] { app.AccountId! });

        await app.Pipeline.UserLocationAsync("offline");
        var gone = await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.Location == "");
        await Assert.That(gone.CurrentInstance.RemovedUserIds).IsEquivalentTo(new[] { app.AccountId! });
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
        await Assert.That(live.Deltas(1).Select(d => d.Rev)).IsEquivalentTo(Enumerable.Range(2, live.Deltas(1).Count).Select(i => (ulong)i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task What_a_row_shows_changing_sends_that_row_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var guest = app.Vrchat.User("usr_ci_guest", "Guest");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-rows");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"), GameLog.PlayerJoined("Guest", guest.Id), GameLog.PlayerJoined("Other", "usr_ci_other"));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Players.Count).IsEqualTo(3);

        async Task<CurrentInstancePlayer> GuestRowAsync()
        {
            var delta = await live.DeltaAsync(1);
            await Assert.That(delta.CurrentInstance.Instance).IsNull();
            await Assert.That(delta.CurrentInstance.RemovedUserIds).IsEmpty();
            // Their row only: the others show nothing new.
            return delta.CurrentInstance.Upserts.Single(p => p.UserId == guest.Id);
        }

        // Their profile, written by whichever path fetched it.
        await using (var db = app.CreateDbContext())
        {
            var user = await db.Users.FindAsync(guest.Id);
            user!.DisplayName = "Guest Renamed";
            user.TrustLevel = "Known User";
            user.Tags = ["system_trust_known"];
            user.AgeVerificationStatus = "18+";
            await db.SaveChangesAsync();
        }
        var renamed = await GuestRowAsync();
        await Assert.That((renamed.DisplayName, renamed.TrustLevel, renamed.AgeVerified)).IsEqualTo(("Guest Renamed", "Known User", true));

        // VRCXD's memo on them, set and deleted.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsync($"/1/users/{guest.Id}/memo", JsonContent("""{"memo":"owes me a drink"}""")), "memo");
        await Assert.That((await GuestRowAsync()).Memo).IsEqualTo("owes me a drink");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync($"/1/users/{guest.Id}/memo"), "memo delete");
        await Assert.That((await GuestRowAsync()).Memo).IsEqualTo("");

        // A moderation, and its removal, which is one bulk statement.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"moderations/{guest.Id}/block"), null), "block");
        await Assert.That((await GuestRowAsync()).IsBlocked).IsTrue();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath($"moderations/{guest.Id}/block")), "unblock");
        await Assert.That((await GuestRowAsync()).IsBlocked).IsFalse();

        // The account's VRChat note on them, as a sync stores it.
        await using (var db = app.CreateDbContext())
        {
            db.UserNotes.Add(new UserNote { Id = "unt_ci", OwnerUserId = app.AccountId!, TargetUserId = guest.Id, Note = "from the club", FetchedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await Assert.That((await GuestRowAsync()).Note).IsEqualTo("from the club");

        // Befriending them.
        await app.Pipeline.FriendAddAsync(guest);
        var friend = await live.DeltaAsync(1, d => d.CurrentInstance.Upserts.Any(p => p.UserId == guest.Id && p.IsFriend));
        await Assert.That(friend.CurrentInstance.Upserts.Select(p => p.UserId)).IsEquivalentTo(new[] { guest.Id });

        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
        await Assert.That(live.Deltas(1).Select(d => d.Rev)).IsEquivalentTo(Enumerable.Range(2, live.Deltas(1).Count).Select(i => (ulong)i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_worlds_record_and_the_accounts_home_changing_send_the_instance_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_ci_club", "Club");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-world");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Instance.World.IsHome).IsFalse();

        await using (var db = app.CreateDbContext())
        {
            var world = await db.Worlds.FindAsync("wrld_ci_club");
            world!.Description = "A club";
            world.Capacity = 32;
            await db.SaveChangesAsync();
        }
        var described = await live.DeltaAsync(1);
        await Assert.That((described.CurrentInstance.Instance.Location, described.CurrentInstance.Instance.World.Description, described.CurrentInstance.Instance.World.Capacity)).IsEqualTo((Here, "A club", 32u));
        await Assert.That(described.CurrentInstance.Upserts).IsEmpty();

        // Set in one bulk statement.
        await Assert.That((await app.Api.PutAsync(app.AccountPath("home/wrld_ci_club"), null)).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var home = await live.DeltaAsync(1, d => d.CurrentInstance.Instance?.World?.IsHome == true);
        await Assert.That(home.CurrentInstance.Upserts).IsEmpty();

        // Another world's record is not this instance's.
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_ci_elsewhere", Name = "Elsewhere", FirstSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, Quiet);
        await AssertIsRestAsync(Applied(snapshot, live.Deltas(1)), await app.GetJsonAsync(app.AccountPath("player-list")));
    }

    [Test]
    public async Task Changes_within_the_window_are_one_delta_and_a_change_nobody_can_see_is_none()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Services.GetRequiredService<CurrentInstanceTopic>().CoalesceWindow = TimeSpan.FromSeconds(1);
        await using var pc = await app.ConnectDesktopAsync("pc-ci-burst");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);

        // Three batches inside one window; one of the players is gone again by its end.
        await pc.SendLogAsync(GameLog.PlayerJoined("One", "usr_ci_one"));
        await pc.SendLogAsync(GameLog.PlayerJoined("Two", "usr_ci_two"));
        await pc.SendLogAsync(GameLog.PlayerLeft("One", "usr_ci_one"));

        var delta = await live.DeltaAsync(1);
        await Assert.That(delta.Rev).IsEqualTo(2ul);
        await Assert.That(delta.CurrentInstance.Upserts.Select(p => p.UserId)).IsEquivalentTo(new[] { "usr_ci_two" });
        await Assert.That(delta.CurrentInstance.RemovedUserIds).IsEmpty();

        // Someone in the instance written again with the same values, a stranger changing, and
        // someone coming and going elsewhere: read again where it could matter, found equal, not sent.
        await using (var db = app.CreateDbContext())
        {
            var two = await db.Users.FindAsync("usr_ci_two");
            two!.DisplayName = "Two ";
            await db.SaveChangesAsync();
            two.DisplayName = "Two";
            await db.SaveChangesAsync();
            db.Users.Add(new User { Id = "usr_ci_stranger", DisplayName = "Stranger" });
            await db.SaveChangesAsync();
            (await db.Users.FindAsync("usr_ci_stranger"))!.DisplayName = "Stranger2";
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(1, TimeSpan.FromSeconds(2));
    }

    [Test]
    public async Task Unsubscribing_stops_the_deltas_and_the_last_one_out_drops_the_feed()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var topic = app.Services.GetRequiredService<CurrentInstanceTopic>();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-unsub");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await live.SubscribeSnapshotAsync(2, Topic, app.AccountId);
        await Assert.That(topic.FeedCount).IsEqualTo(1);

        await live.UnsubscribeAsync(1);
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_ci_guest"));
        await live.DeltaAsync(2);
        await live.AssertNoDeltaAsync(1, Quiet);

        await live.UnsubscribeAsync(2);
        await live.PingAsync();
        await Assert.That(topic.FeedCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_closed_connection_takes_its_subscriptions_with_it_and_a_reconnect_gets_a_fresh_snapshot()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var topic = app.Services.GetRequiredService<CurrentInstanceTopic>();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-reconnect");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        var first = await app.ConnectLiveAsync();
        await first.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await first.DisposeAsync();
        await VrcxScenario.EventuallyAsync(() => topic.FeedCount == 0);
        await Assert.That(topic.FeedCount).IsEqualTo(0);

        // Missed while away.
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_ci_guest"), GameLog.Location(There, "Bar"), GameLog.PlayerJoined("Late", "usr_ci_late"));

        await using var again = await app.ConnectLiveAsync();
        var snapshot = await again.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await Assert.That(snapshot.CurrentInstance.Instance.Location).IsEqualTo(There);
        await Assert.That(snapshot.CurrentInstance.Players.Select(p => p.UserId)).IsEquivalentTo(new[] { app.AccountId!, "usr_ci_late" });
    }

    [Test]
    public async Task Another_accounts_instance_sends_this_subscription_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        const string other = "usr_ci_other_account";
        var at = DateTimeOffset.UtcNow.AddMinutes(-5);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = other, DisplayName = "Other" });
            db.Users.Add(new User { Id = "usr_ci_theirs", DisplayName = "Theirs" });
            db.Accounts.Add(new Account { UserId = other, LoggedInAt = at });
            db.Worlds.Add(new World { Id = "wrld_ci_bar", Name = "Bar", FirstSeenAt = at });
            db.Instances.Add(new Instance { Location = There, WorldId = "wrld_ci_bar", InstanceId = "7~region(eu)", InstanceName = "7", Type = InstanceAccessType.Public, FirstSeenAt = at });
            db.InstanceVisits.Add(new InstanceVisit { UserId = other, InstanceLocation = There, JoinedAt = at, Source = VisitSource.GameLog });
            db.InstanceVisits.Add(new InstanceVisit { UserId = "usr_ci_theirs", InstanceLocation = There, JoinedAt = at, Source = VisitSource.GameLog });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-ci-mine");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await using var live = await app.ConnectLiveAsync();
        var mine = await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        var theirs = await live.SubscribeSnapshotAsync(2, Topic, other);
        await Assert.That(mine.CurrentInstance.Instance.Location).IsEqualTo(Here);
        await Assert.That(theirs.CurrentInstance.Instance.Location).IsEqualTo(There);
        await Assert.That(theirs.CurrentInstance.Players.Select(p => p.UserId)).IsEquivalentTo(new[] { other, "usr_ci_theirs" });

        // Someone joins this account's instance: nothing for the other one.
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_ci_guest"));
        await live.DeltaAsync(1, d => d.CurrentInstance.Upserts.Any(p => p.UserId == "usr_ci_guest"));
        await live.AssertNoDeltaAsync(2, Quiet);

        // Someone leaves theirs: nothing for this one.
        await using (var db = app.CreateDbContext())
        {
            var visit = await db.InstanceVisits.SingleAsync(v => v.UserId == "usr_ci_theirs" && v.LeftAt == null);
            visit.LeftAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        var left = await live.DeltaAsync(2);
        await Assert.That(left.CurrentInstance.RemovedUserIds).IsEquivalentTo(new[] { "usr_ci_theirs" });
        await live.AssertNoDeltaAsync(1, Quiet);

        // The account blocking someone is its own mark, not the other account's.
        await using (var db = app.CreateDbContext())
        {
            db.PlayerModerations.Add(new PlayerModeration { Id = "pmod_ci", OwnerUserId = app.AccountId!, TargetUserId = other, Type = "block", FetchedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await live.AssertNoDeltaAsync(2, Quiet);
    }

    [Test]
    public async Task Unknown_accounts_are_refused_and_a_connection_too_far_behind_is_closed_for_overflow_not_deltas_dropped()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var hub = app.Services.GetRequiredService<TopicHub>();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-overflow");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await using var live = await app.ConnectLiveAsync();

        await live.SubscribeAsync(1, Topic, "usr_not_logged_in");
        await Assert.That((await live.ClosedAsync(1)).Reason).IsEqualTo(TopicCloseReason.UnknownAccount);
        await live.SubscribeAsync(2, Topic, null);
        await Assert.That((await live.ClosedAsync(2)).Reason).IsEqualTo(TopicCloseReason.BadRequest);

        // Nothing may wait: the delta is too much for this connection, so the subscription ends.
        await live.SubscribeSnapshotAsync(3, Topic, app.AccountId);
        hub.MaxQueued = 0;
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_ci_guest"));
        await Assert.That((await live.ClosedAsync(3)).Reason).IsEqualTo(TopicCloseReason.Overflow);
        await Assert.That(live.Deltas(3)).IsEmpty();

        // Caught up again, the client's resubscribe starts over with a snapshot that has what it missed.
        hub.MaxQueued = 256;
        var snapshot = await live.SubscribeSnapshotAsync(4, Topic, app.AccountId);
        await Assert.That(snapshot.CurrentInstance.Players.Select(p => p.UserId)).Contains("usr_ci_guest");
    }

    [Test]
    public async Task The_topic_asks_vrchat_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        var guest = app.Vrchat.User("usr_ci_guest", "Guest");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-ci-budget");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await using var live = await app.ConnectLiveAsync();
        app.Vrchat.ClearRequests();

        await live.SubscribeSnapshotAsync(1, Topic, app.AccountId);
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", guest.Id));
        await live.DeltaAsync(1);
        await pc.SendLogAsync(GameLog.Location(There, "Bar"));
        await live.DeltaAsync(1);
        await live.SubscribeSnapshotAsync(2, Topic, app.AccountId);

        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }
}
