using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Regressions;

[Category("Regression")]
public sealed class GameLogRegressions
{
    private const string Here = "wrld_club:777~friends(usr_host)~region(eu)";

    // Join/leave rows for players who are not friends were stored without their user id.
    [Test, Issue(694)]
    public async Task Issue_694_players_who_are_not_friends_keep_their_user_id()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-694");

        await pc.SendLogAsync(
            GameLog.Location(Here, "Club"),
            GameLog.PlayerJoined("Stranger", "usr_stranger"),
            GameLog.PlayerLeft("Stranger", "usr_stranger"));

        var rows = (await app.GetJsonAsync(app.AccountPath("game-log?types=OnPlayerJoined,OnPlayerLeft"))).EnumerateArray().ToList();
        await Assert.That(rows.Count).IsEqualTo(2);
        await Assert.That(rows.All(r => r.GetProperty("userId").GetString() == "usr_stranger")).IsTrue();
    }

    // Upstream db7cb63b: the Player List showed no rank, status or bio links for players who are
    // not friends. The original fetches everyone it sees join (users/{id} and profile/{id}).
    [Test]
    public async Task Players_seen_joining_are_fetched_for_the_player_list()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_stranger", "Stranger", u => u.Bio("hello", "https://example.com/stranger").Status("busy", "exploring"));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-db7cb63b");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"), GameLog.PlayerJoined("Stranger", "usr_stranger"));
        app.Vrchat.ClearRequests();

        await app.Jobs.ProfileRefreshAsync();

        app.Vrchat.AssertCalled("GET", "users/usr_stranger");
        app.Vrchat.AssertCalled("GET", "profile/usr_stranger");
        var players = (await app.GetJsonAsync(app.AccountPath("player-list"))).GetProperty("players").EnumerateArray().ToList();
        var stranger = players.Single(p => p.GetProperty("userId").GetString() == "usr_stranger");
        await Assert.That(stranger.GetProperty("statusDescription").GetString()).IsEqualTo("exploring");
        await Assert.That(stranger.GetProperty("bioLinks")[0].GetString()).IsEqualTo("https://example.com/stranger");

        // Fetched once: the next tick does not ask again.
        app.Vrchat.ClearRequests();
        await app.Jobs.ProfileRefreshAsync();
        app.Vrchat.AssertNotCalled("GET", "users/usr_stranger");
    }

    // After quitting VRChat the app kept showing the old location. The quit line ends the stay:
    // everyone's visit closes and the player list is empty.
    [Test, Issue(357)]
    public async Task Issue_357_quitting_the_game_ends_the_stay()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-357");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"), GameLog.PlayerJoined("Guest", "usr_guest"));
        await Assert.That((await app.GetJsonAsync(app.AccountPath("player-list"))).GetProperty("players").GetArrayLength()).IsEqualTo(2);

        await pc.SendLogAsync(GameLog.Quit());

        var left = await live.WaitForAsync<InstanceVisitChanged>(v => !v.Joined && v.UserId == "usr_guest");
        await Assert.That(left.Source).IsEqualTo("game_log");
        await live.WaitForAsync<InstanceVisitChanged>(v => !v.Joined && v.UserId == app.AccountId);
        var list = await app.GetJsonAsync(app.AccountPath("player-list"));
        await Assert.That(list.GetProperty("players").GetArrayLength()).IsEqualTo(0);
        var instance = await app.GetJsonAsync("/1/instances/" + Uri.EscapeDataString(Here));
        await Assert.That(instance.GetProperty("present").GetArrayLength()).IsEqualTo(0);
    }

    // The Player List timer of someone reset to zero when the account befriended them mid-stay.
    [Test, Issue(837)]
    public async Task Issue_837_befriending_someone_in_the_instance_keeps_their_join_time()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-837");
        var joinedAt = app.Time.GetUtcNow();
        await pc.SendLogAsync(GameLog.Location(Here, "Club").At(joinedAt), GameLog.PlayerJoined("Grace", "usr_grace").At(joinedAt));

        app.Time.Advance(TimeSpan.FromMinutes(25));
        var grace = app.Vrchat.User("usr_grace", "Grace", u => u.OnlineAt(Here));
        await app.Pipeline.FriendAddAsync(grace);
        await app.Pipeline.FriendLocationAsync(grace, Here);

        var player = (await app.GetJsonAsync(app.AccountPath("player-list"))).GetProperty("players").EnumerateArray()
            .Single(p => p.GetProperty("userId").GetString() == "usr_grace");
        await Assert.That(player.GetProperty("isFriend").GetBoolean()).IsTrue();
        await Assert.That(player.GetProperty("joinedAt").GetDateTimeOffset()).IsEqualTo(joinedAt);
    }

    // Avatar changes from the game log were dropped by the server. As the original: the first avatar
    // seen per player and repeats are not changes; a switch is, and it is stored with the player.
    [Test, Issue(682)]
    public async Task Issue_682_avatar_changes_are_stored_after_the_first_sighting()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-682");

        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me"),
            GameLog.Location(Here, "Club"),
            GameLog.PlayerJoined("Dancer", "usr_dancer"),
            GameLog.AvatarChange("Dancer", "Robot"),
            GameLog.AvatarChange("Dancer", "Robot"),
            GameLog.AvatarChange("Dancer", "Fox"),
            GameLog.PlayerLeft("Dancer", "usr_dancer"),
            GameLog.PlayerJoined("Dancer", "usr_dancer"),
            GameLog.AvatarChange("Dancer", "Cat"));

        await using var db = app.CreateDbContext();
        var changes = db.GameLogEvents.Where(e => e.Kind == "AvatarChange").OrderBy(e => e.Id).ToList();
        await Assert.That(changes.Count).IsEqualTo(1);
        await Assert.That(changes[0].Data).IsEqualTo("Fox");
        await Assert.That(changes[0].UserId).IsEqualTo("usr_dancer");
        await Assert.That(changes[0].DisplayName).IsEqualTo("Dancer");
    }

    // "Destination set" was dropped, so stays in the instance being left ran on until the next
    // instance loaded. As the original, the destination line ends every stay there.
    [Test, Issue(29)]
    public async Task Issue_29_a_destination_line_ends_the_stays_in_the_instance_being_left()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-29");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        const string Next = "wrld_next:1~region(eu)";

        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(t0),
            GameLog.Location(Here, "Club").At(t0),
            GameLog.PlayerJoined("Guest", "usr_guest").At(t0.AddSeconds(5)),
            GameLog.LocationDestination(Next).At(t0.AddMinutes(2)),
            GameLog.Location(Next, "Next").At(t0.AddMinutes(3)));

        await using var db = app.CreateDbContext();
        var guest = db.InstanceVisits.Single(v => v.UserId == "usr_guest");
        await Assert.That(guest.LeftAt?.ToUnixTimeMilliseconds()).IsEqualTo(t0.AddMinutes(2).ToUnixTimeMilliseconds());
        var mine = db.InstanceVisits.Where(v => v.UserId == app.AccountId).OrderBy(v => v.JoinedAt).ToList();
        await Assert.That(mine.Count).IsEqualTo(2);
        await Assert.That(mine[0].LeftAt?.ToUnixTimeMilliseconds()).IsEqualTo(t0.AddMinutes(2).ToUnixTimeMilliseconds());
        await Assert.That(mine[1].InstanceLocation).IsEqualTo(Next);
        await Assert.That(mine[1].LeftAt).IsNull();
    }

    // The previous-instance player list had no friend or favourite markers.
    [Test, Pr(777)]
    public async Task Pr_777_previous_instance_players_mark_friends_and_favorites()
    {
        await using var app = await VrcxScenario.StartAsync();
        var pal = app.Vrchat.Friend("usr_pal", "Pal");
        app.Vrchat.Friend("usr_fave", "Fave");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Favorites.Add(new VRCX.Common.VrcxDb.Favorite { Id = "fvrt_777", OwnerUserId = app.AccountId!, Type = VRCX.Common.VrcxDb.FavoriteType.Friend, TargetId = "usr_fave", GroupName = "group_0", FirstSeenAt = DateTimeOffset.UtcNow, FetchedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-777");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(t0),
            GameLog.Location(Here, "Club").At(t0),
            GameLog.PlayerJoined("Pal", pal.Id).At(t0.AddSeconds(1)),
            GameLog.PlayerJoined("Fave", "usr_fave").At(t0.AddSeconds(2)),
            GameLog.PlayerJoined("Stranger", "usr_stranger").At(t0.AddSeconds(3)));

        var players = (await app.GetJsonAsync(app.AccountPath($"previous-instances/players?location={Uri.EscapeDataString(Here)}"))).GetProperty("players").EnumerateArray()
            .ToDictionary(p => p.GetProperty("userId").GetString()!, p => (p.GetProperty("isFriend").GetBoolean(), p.GetProperty("isFavorite").GetBoolean()));
        await Assert.That(players["usr_pal"]).IsEqualTo((true, false));
        await Assert.That(players["usr_fave"]).IsEqualTo((true, true));
        await Assert.That(players["usr_stranger"]).IsEqualTo((false, false));
    }

    // A friend whose location VRChat hides but who is in the game's instance belongs under Same
    // Instance; the sidebar learns who is there from the game log.
    // Third party apps and the player list's count read who is in the world from the game instance, which follows joins and leaves.
    [Test, Pr(1138), Issue(684), Issue(624)]
    public async Task Pr_1138_the_game_instance_lists_who_the_game_log_has_there()
    {
        await using var app = await VrcxScenario.StartAsync();
        var hidden = app.Vrchat.Friend("usr_hidden", "Hidden", u => u.OnlineAt("private"));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1138");
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-5);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(t0),
            GameLog.Location(Here, "Club").At(t0),
            GameLog.PlayerJoined("Hidden", hidden.Id).At(t0.AddSeconds(1)),
            GameLog.PlayerJoined("Gone", "usr_gone").At(t0.AddSeconds(2)),
            GameLog.PlayerLeft("Gone", "usr_gone").At(t0.AddSeconds(3)));

        var game = await app.GetJsonAsync(app.AccountPath("game/instance"));
        await Assert.That(game.GetProperty("location").GetString()).IsEqualTo(Here);
        await Assert.That(game.GetProperty("playerIds").EnumerateArray().Select(p => p.GetString()!)).IsEquivalentTo(new[] { hidden.Id });
        // When the game joined, for the wrist overlay's timer.
        await Assert.That(Math.Abs((game.GetProperty("joinedAt").GetDateTimeOffset() - t0).TotalMilliseconds)).IsLessThan(1);
    }

    // A video's row in the game log could not be deleted: nothing happened.
    [Test, Issue(1845)]
    public async Task Issue_1845_a_video_play_can_be_deleted_from_the_game_log()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1845");
        await pc.SendLogAsync(GameLog.Location(Here, "Club"), GameLog.VideoPlay("https://example.test/unwanted"));
        var row = (await app.GetJsonAsync(app.AccountPath("game-log?types=VideoPlay"))).EnumerateArray().Single();
        var key = row.GetProperty("key").GetString()!;

        var deleted = await app.Api.DeleteAsync(app.AccountPath($"game-log/{Uri.EscapeDataString(key)}"));

        await Assert.That(deleted.IsSuccessStatusCode).IsTrue();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("game-log?types=VideoPlay"))).GetArrayLength()).IsEqualTo(0);
    }

    // The player list sometimes showed the wrong time in the instance for yourself, until your own
    // user page was opened. The timer counts from the latest time the game entered the instance.
    [Test, Issue(1493)]
    public async Task Issue_1493_your_own_timer_counts_from_the_latest_time_you_entered_the_instance()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1493");
        var t = app.Time.GetUtcNow().AddHours(-1);
        t = new DateTimeOffset(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        var again = t.AddMinutes(20);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(t),
            GameLog.Location(Here, "Club").At(t),
            GameLog.PlayerJoined("Me", app.AccountId).At(t.AddSeconds(1)),
            GameLog.Location("wrld_elsewhere:1~region(eu)", "Elsewhere").At(t.AddMinutes(10)),
            GameLog.PlayerJoined("Me", app.AccountId).At(t.AddMinutes(10).AddSeconds(1)),
            GameLog.Location(Here, "Club").At(again),
            GameLog.PlayerJoined("Me", app.AccountId).At(again.AddSeconds(1)));

        async Task<(DateTimeOffset Instance, DateTimeOffset Self)> TimersAsync()
        {
            var list = await app.GetJsonAsync(app.AccountPath("player-list"));
            var self = list.GetProperty("players").EnumerateArray().Single(p => p.GetProperty("userId").GetString() == app.AccountId);
            return (list.GetProperty("joinedAt").GetDateTimeOffset(), self.GetProperty("joinedAt").GetDateTimeOffset());
        }
        var before = await TimersAsync();
        await Assert.That(before.Instance).IsEqualTo(again);
        await Assert.That(before.Self).IsGreaterThanOrEqualTo(again);
        await Assert.That(before.Self).IsLessThanOrEqualTo(again.AddSeconds(1));

        await app.GetJsonAsync($"/1/users/{app.AccountId}?refresh=true&account={app.AccountId}");

        await Assert.That(await TimersAsync()).IsEqualTo(before);
    }

    // A full private instance could not be returned to: nothing kept its whole tag, nonce and all,
    // to create or invite oneself to it again.
    [Test, Issue(192)]
    public async Task Issue_192_previous_instances_keep_the_whole_location_tag()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-192");
        const string tag = "wrld_club:4242~private(usr_host)~canRequestInvite~region(jp)~nonce(0123ABCD-0000-4000-8000-000000000192)";
        await pc.SendLogAsync(GameLog.Location(tag, "Club"), GameLog.Location(Here, "Club"));
        await app.RestartAsync();

        var history = await app.GetJsonAsync(app.AccountPath("previous-instances?worldId=wrld_club"));

        await Assert.That(history.EnumerateArray().Select(r => r.GetProperty("location").GetString()!)).Contains(tag);
    }

    // Only the last few days, or a fixed few thousand rows, could be looked back at. The original
    // capped what it held at 5000 rows; everything stored is kept and can be asked for.
    [Test, Issue(220), Issue(287)]
    public async Task Issue_287_feed_and_game_log_history_past_5000_entries_is_all_there()
    {
        const int rows = 5_100;
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await app.LoginAsync();
        var start = app.Time.GetUtcNow().AddDays(-400);
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < rows; i++)
            {
                var at = start.AddMinutes(i);
                db.UserStatusChanges.Add(new UserStatusChange { UserId = alice.Id, ChangedAt = at, Status = "busy", StatusDescription = $"entry {i}", PreviousStatus = "active" });
                db.GameLogEvents.Add(new GameLogEvent { At = at, Kind = "Event", Data = $"entry {i}" });
            }
            await db.SaveChangesAsync();
        }

        var feed = (await app.GetJsonAsync(app.AccountPath("feed?types=Status&limit=10000"))).EnumerateArray().ToList();
        var log = (await app.GetJsonAsync(app.AccountPath("game-log?types=Event&limit=10000"))).EnumerateArray().ToList();

        await Assert.That(feed.Count).IsEqualTo(rows);
        await Assert.That(log.Count).IsEqualTo(rows);
        await Assert.That(log[^1].GetProperty("data").GetString()).IsEqualTo("entry 0");
    }

    // Finding who was in a room a month ago meant raising the table size and reading through it:
    // the search goes through everything stored, not just the rows on the page.
    [Test, Issue(303)]
    public async Task Issue_303_a_name_search_finds_an_entry_older_than_the_page_shows()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-303");
        var old = app.Time.GetUtcNow().AddDays(-35);
        await pc.SendLogAsync(
            GameLog.Location(Here, "Club").At(old),
            GameLog.PlayerJoined("Long Ago Pal", "usr_long_ago").At(old.AddMinutes(1)),
            GameLog.Location("wrld_club:778~region(eu)", "Club").At(old.AddMinutes(30)));
        await pc.SendLogAsync(Enumerable.Range(0, 60).Select(i => GameLog.PlayerJoined($"Guest {i}", $"usr_guest{i:D2}")).ToArray());

        var page = (await app.GetJsonAsync(app.AccountPath("game-log?types=OnPlayerJoined&limit=50"))).EnumerateArray().ToList();
        var found = (await app.GetJsonAsync(app.AccountPath("game-log?types=OnPlayerJoined&limit=50&search=long%20ago"))).EnumerateArray().ToList();

        await Assert.That(page.Any(r => r.GetProperty("userId").GetString() == "usr_long_ago")).IsFalse();
        await Assert.That(found.Single().GetProperty("displayName").GetString()).IsEqualTo("Long Ago Pal");
    }

    // A video that was not really watched stayed in the game log with no way to clear just that line.
    [Test, Issue(508)]
    public async Task Issue_508_one_game_log_entry_can_be_deleted_on_its_own()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-508");
        await pc.SendLogAsync(
            GameLog.Location(Here, "Club"),
            GameLog.VideoPlay("https://example.com/episode-1.mp4"),
            GameLog.VideoPlay("https://example.com/episode-2.mp4"));
        async Task<List<JsonElement>> VideosAsync() => (await app.GetJsonAsync(app.AccountPath("game-log?types=VideoPlay"))).EnumerateArray().ToList();
        var second = (await VideosAsync()).Single(r => r.GetProperty("videoUrl").GetString()!.EndsWith("episode-2.mp4", StringComparison.Ordinal));

        var response = await app.Api.DeleteAsync(app.AccountPath($"game-log/{second.GetProperty("key").GetString()}"));
        await VrcxScenario.EnsureSuccessAsync(response, "delete game log entry");

        await Assert.That((await VideosAsync()).Select(r => r.GetProperty("videoUrl").GetString()!)).IsEquivalentTo(["https://example.com/episode-1.mp4"]);
    }

    // Looking through a user's previous instances made VRChat open those instances again, which a
    // group's audit log showed. Reading the history asks VRChat for nothing, and looking at one
    // instance only reads it.
    [Test, Issue(1400)]
    public async Task Issue_1400_looking_through_previous_instances_reopens_none()
    {
        await using var app = await VrcxScenario.StartAsync();
        var pal = app.Vrchat.Friend("usr_history", "Pal");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1400");
        const string first = "wrld_club:1~group(grp_club)~groupAccessType(public)~region(eu)";
        const string second = "wrld_club:2~group(grp_club)~groupAccessType(public)~region(eu)";
        var t = app.Time.GetUtcNow().AddHours(-3);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(t),
            GameLog.Location(first, "Club").At(t),
            GameLog.PlayerJoined("Pal", pal.Id).At(t.AddSeconds(5)),
            GameLog.Location(second, "Club").At(t.AddHours(1)),
            GameLog.PlayerJoined("Pal", pal.Id).At(t.AddHours(1).AddSeconds(5)));
        app.Vrchat.ClearRequests();

        var history = await app.GetJsonAsync(app.AccountPath($"previous-instances?userId={pal.Id}"));

        await Assert.That(history.GetArrayLength()).IsEqualTo(2);
        await Assert.That(app.Vrchat.Calls).IsEmpty();

        await app.Api.GetAsync(app.AccountPath($"instances/live?location={Uri.EscapeDataString(first)}"));

        await Assert.That(app.Vrchat.Calls).IsNotEmpty();
        await Assert.That(app.Vrchat.Calls.Where(c => !c.StartsWith("GET ", StringComparison.Ordinal) || c.Contains("shortName", StringComparison.Ordinal))).IsEmpty();
    }

    private static async Task<HttpResponseMessage> SaveGameLogDisabledAsync(VrcxScenario app, bool disabled)
    {
        var body = System.Text.Json.Nodes.JsonNode.Parse((await app.GetJsonAsync(app.AccountPath("settings"))).GetRawText())!.AsObject();
        body["gameLogDisabled"] = disabled;
        return await app.Api.PutAsJsonAsync(app.AccountPath("settings"), body);
    }

    // The original's "Disable GameLog": addGameLogEntry returns before it stores or acts on anything.
    // The lines are still acknowledged, or the agent would send them again for ever.
    [Test, Issue(1586)]
    public async Task Issue_1586_a_disabled_game_log_is_acknowledged_but_stores_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1586");
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(at), GameLog.Location(Here, "Club").At(at.AddSeconds(1)), GameLog.PlayerJoined("Early", "usr_early").At(at.AddSeconds(2)));
        await VrcxScenario.EnsureSuccessAsync(await SaveGameLogDisabledAsync(app, true), "turn the game log off");

        var later = DateTimeOffset.UtcNow;
        var result = await pc.SendLogAsync(
            GameLog.PlayerJoined("Late", "usr_late").At(later.AddSeconds(-5)),
            GameLog.Screenshot("C:/Pictures/a.png").At(later.AddSeconds(-4)),
            GameLog.Quit().At(later));

        await Assert.That(result.Accepted).IsEqualTo(3);
        await Assert.That(result.Actions).IsEmpty();
        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == "usr_late")).IsFalse();
        // What was stored before stays, and the stay it left open is not ended by the skipped quit.
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == "usr_early" && v.LeftAt == null)).IsTrue();
        var served = (await app.GetJsonAsync(app.AccountPath("game-log?types=OnPlayerJoined"))).EnumerateArray().Select(r => r.GetProperty("userId").GetString()).ToList();
        await Assert.That(served).Contains("usr_early");
        await Assert.That(served).DoesNotContain("usr_late");

        // The resume point moved on, so the agent does not send the skipped lines again.
        await pc.DisposeAsync();
        await using var again = await app.ConnectDesktopAsync("pc-1586");
        await Assert.That(again.Resume!.LastEntryAt.ToDateTimeOffset()).IsGreaterThanOrEqualTo(later.AddSeconds(-1));
    }

    // Turning it off again stores what is logged from then on and does not replay the skipped lines.
    [Test, Issue(1586)]
    public async Task Issue_1586_turning_the_game_log_back_on_stores_new_lines_and_does_not_replay_the_skipped()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1586-on");
        var at = DateTimeOffset.UtcNow.AddMinutes(-30);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(at), GameLog.Location(Here, "Club").At(at.AddSeconds(1)));
        await VrcxScenario.EnsureSuccessAsync(await SaveGameLogDisabledAsync(app, true), "turn the game log off");
        await pc.SendLogAsync(GameLog.PlayerJoined("Skipped", "usr_skipped").At(at.AddMinutes(1)));
        await VrcxScenario.EnsureSuccessAsync(await SaveGameLogDisabledAsync(app, false), "turn the game log on");

        await pc.SendLogAsync(GameLog.PlayerJoined("Stored", "usr_stored").At(at.AddMinutes(2)));

        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == "usr_stored")).IsTrue();
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == "usr_skipped")).IsFalse();
    }

    // The original's disableGameLogDialog: "VRChat must be closed", and with the log off the game
    // counts as not running (runUpdateIsGameRunningFlow returns early), until it is turned on again.
    [Test, Issue(1586)]
    public async Task Issue_1586_the_game_log_is_not_turned_off_while_vrchat_runs_and_a_disabled_one_sees_no_game()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1586-run");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await pc.GameRunningAsync(true);

        var refused = await SaveGameLogDisabledAsync(app, true);
        await Assert.That(refused.StatusCode).IsEqualTo(System.Net.HttpStatusCode.Conflict);
        await Assert.That((await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Settings.GameRunning");
        await Assert.That((await app.GetJsonAsync(app.AccountPath("settings"))).GetProperty("gameLogDisabled").GetBoolean()).IsFalse();

        await pc.GameRunningAsync(false);
        await VrcxScenario.EnsureSuccessAsync(await SaveGameLogDisabledAsync(app, true), "turn the game log off");
        await pc.GameRunningAsync(true);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("gameRunning").GetBoolean()).IsFalse();

        // Turning it off again while the game really runs shows it running at once.
        await VrcxScenario.EnsureSuccessAsync(await SaveGameLogDisabledAsync(app, false), "turn the game log on");
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("gameRunning").GetBoolean()).IsTrue();
    }
}
