using System.Net;
using System.Text.Json;
using VRCX.Common.Features.GameLog;
using VRCX.Common.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// The game_log topic on /1/ws (docs/live-topics.md): a subscription's snapshot is what GET game-log
// lists with every type, and the rows the agent's batches store, a stay ending and a row hidden from
// the view reach it as deltas, numbered without gaps, for the account whose game log they are only.
public sealed class GameLogTopicTests
{
    /// <summary>Longer than the coalescing window: a delta that was coming has come by then.</summary>
    private static readonly TimeSpan Quiet = GameLogTopic.DefaultCoalesceWindow * 4;

    private const string Here = "wrld_topic:1~region(eu)";

    /// <summary>A whole second an hour ago: what the agent's log lines carry.</summary>
    private static DateTimeOffset Start()
    {
        var t = DateTimeOffset.UtcNow.AddHours(-1);
        return new DateTimeOffset(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
    }

    private static async Task<JsonElement[]> RestAsync(VrcxScenario app) =>
        (await app.GetJsonAsync(app.AccountPath("game-log?limit=500"))).EnumerateArray().ToArray();

    [Test]
    public async Task The_hello_lists_the_topic_and_the_snapshot_is_what_rest_lists()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.SendLogAsync(
            GameLog.Location(Here, "Topic World").At(t),
            GameLog.PlayerJoined("Guest", "usr_topic_guest").At(t.AddSeconds(1)),
            GameLog.VideoPlay("https://example.test/video", "Guest").At(t.AddSeconds(2)),
            GameLog.Event("Something happened").At(t.AddSeconds(3)),
            GameLog.PlayerLeft("Guest", "usr_topic_guest").At(t.AddSeconds(4)));

        await using var live = await app.ConnectLiveAsync();
        var hello = live.Received.First(m => m.MessageCase == ServerMessage.MessageOneofCase.Hello).Hello;
        await Assert.That(hello.Topics).Contains(GameLogTopic.TopicName);

        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        var rest = await RestAsync(app);

        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await Assert.That(snapshot.GameLog.Rows.Select(r => r.Key)).IsEquivalentTo(rest.Select(r => r.GetProperty("key").GetString()!), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(snapshot.GameLog.Rows.Select(r => r.Type)).IsEquivalentTo(new[] { "OnPlayerLeft", "Event", "VideoPlay", "OnPlayerJoined", "Location" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        foreach (var row in snapshot.GameLog.Rows)
        {
            var restRow = rest.Single(r => r.GetProperty("key").GetString() == row.Key);
            await Assert.That(row.Id).IsEqualTo(restRow.GetProperty("id").GetInt64());
            await Assert.That(row.CreatedAt.ToDateTimeOffset()).IsEqualTo(restRow.GetProperty("createdAt").GetDateTimeOffset());
            await Assert.That(row.Location).IsEqualTo(restRow.GetProperty("location").GetString() ?? "");
            await Assert.That(row.DisplayName).IsEqualTo(restRow.TryGetProperty("displayName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : "");
        }
        var left = snapshot.GameLog.Rows.Single(r => r.Type == "OnPlayerLeft");
        await Assert.That((left.UserId, left.DisplayName, left.TimeMs)).IsEqualTo(("usr_topic_guest", "Guest", 3000L));
        await Assert.That(snapshot.GameLog.Rows.Single(r => r.Type == "Location").WorldName).IsEqualTo("Topic World");
        await Assert.That(snapshot.GameLog.Rows.Single(r => r.Type == "VideoPlay").VideoUrl).IsEqualTo("https://example.test/video");
    }

    [Test]
    public async Task Lines_the_agent_sends_and_a_stay_ending_are_whole_row_deltas_numbered_one_after_another()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.SendLogAsync(GameLog.Location(Here, "Topic World").At(t));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        var stay = snapshot.GameLog.Rows.Single();
        await Assert.That(stay.HasTimeMs).IsFalse();

        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_topic_guest").At(t.AddSeconds(1)));
        var joined = await live.DeltaAsync(1);
        await Assert.That(joined.Rev).IsEqualTo(2ul);
        var row = joined.GameLog.Upserts.Single();
        await Assert.That((row.Type, row.UserId, row.DisplayName, row.Location)).IsEqualTo(("OnPlayerJoined", "usr_topic_guest", "Guest", Here));
        await Assert.That(joined.GameLog.RemovedKeys).IsEmpty();

        await pc.SendLogAsync(GameLog.PlayerLeft("Guest", "usr_topic_guest").At(t.AddSeconds(3)));
        var left = await live.DeltaAsync(1, d => d.Rev == 3);
        // The join row did not change, so only the new row comes.
        await Assert.That(left.GameLog.Upserts.Select(r => (r.Type, r.TimeMs))).IsEquivalentTo(new[] { ("OnPlayerLeft", 2000L) });

        // The account going elsewhere ends its own stay: its Location row now says how long it lasted.
        await pc.SendLogAsync(GameLog.Location("wrld_topic_next:1~region(eu)", "Next World").At(t.AddSeconds(10)));
        var moved = await live.DeltaAsync(1, d => d.Rev == 4);
        var ended = moved.GameLog.Upserts.Single(r => r.Key == stay.Key);
        await Assert.That(ended.TimeMs).IsEqualTo(10_000L);
        await Assert.That(moved.GameLog.Upserts.Single(r => r.Key != stay.Key).WorldName).IsEqualTo("Next World");

        var rest = await RestAsync(app);
        await Assert.That(rest.Select(r => r.GetProperty("key").GetString())).Contains(row.Key);
    }

    [Test]
    public async Task Hiding_a_row_from_the_view_removes_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.SendLogAsync(GameLog.Location(Here, "Topic World").At(t), GameLog.Event("Hide me").At(t.AddSeconds(1)));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        var key = snapshot.GameLog.Rows.Single(r => r.Type == "Event").Key;

        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"game-log/{key}"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var removed = await live.DeltaAsync(1);
        await Assert.That(removed.Rev).IsEqualTo(2ul);
        await Assert.That(removed.GameLog.RemovedKeys).IsEquivalentTo(new[] { key });
        await Assert.That(removed.GameLog.Upserts).IsEmpty();
        await Assert.That((await RestAsync(app)).Select(r => r.GetProperty("key").GetString())).DoesNotContain(key);
    }

    [Test]
    public async Task What_another_accounts_pc_logs_where_this_account_never_was_sends_it_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var mine = await app.ConnectDesktopAsync("pc-topic-mine");
        await mine.SendLogAsync(GameLog.Location(Here, "Topic World").At(t));
        await using var live = await app.ConnectLiveAsync();
        await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);

        await using var theirs = await app.ConnectDesktopAsync("pc-topic-theirs", signedInAs: "usr_topic_other_account");
        await theirs.SendLogAsync(
            GameLog.Location("wrld_topic_elsewhere:1~region(eu)", "Elsewhere").At(t),
            GameLog.PlayerJoined("Stranger", "usr_topic_stranger").At(t.AddSeconds(1)),
            GameLog.Event("Theirs happened").At(t.AddSeconds(2)));
        await live.AssertNoDeltaAsync(1, Quiet);

        // Their PC's lines did not stop this account's own from coming.
        await mine.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_topic_guest").At(t.AddSeconds(3)));
        var delta = await live.DeltaAsync(1);
        await Assert.That(delta.Rev).IsEqualTo(2ul);
        await Assert.That(delta.GameLog.Upserts.Select(r => r.UserId)).IsEquivalentTo(new[] { "usr_topic_guest" });
    }

    [Test]
    public async Task A_player_changing_their_name_or_becoming_a_friend_sends_their_rows_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.SendLogAsync(
            GameLog.Location(Here, "Topic World").At(t),
            GameLog.PlayerJoined("Guest", "usr_topic_guest").At(t.AddSeconds(1)),
            GameLog.PlayerJoined("Other", "usr_topic_other").At(t.AddSeconds(2)));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        var guestRow = snapshot.GameLog.Rows.Single(r => r.UserId == "usr_topic_guest");
        await Assert.That(guestRow.IsFriend).IsFalse();

        await using (var db = app.CreateDbContext())
        {
            (await db.Users.FindAsync("usr_topic_guest"))!.DisplayName = "Guest Renamed";
            await db.SaveChangesAsync();
        }
        var renamed = await live.DeltaAsync(1);
        await Assert.That(renamed.GameLog.Upserts.Select(r => (r.Key, r.DisplayName))).IsEquivalentTo(new[] { (guestRow.Key, "Guest Renamed") });

        await using (var db = app.CreateDbContext())
        {
            db.Friendships.Add(new Friendship { OwnerUserId = app.AccountId!, FriendUserId = "usr_topic_guest", FriendNumber = 7, StartedAt = t, LastConfirmedAt = t });
            await db.SaveChangesAsync();
        }
        var befriended = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(befriended.GameLog.Upserts.Select(r => (r.Key, r.IsFriend))).IsEquivalentTo(new[] { (guestRow.Key, true) });
    }

    [Test]
    public async Task After_unsubscribing_nothing_comes_and_a_new_subscription_starts_from_a_fresh_snapshot()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.SendLogAsync(GameLog.Location(Here, "Topic World").At(t));
        await using (var first = await app.ConnectLiveAsync())
        {
            await first.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
            await first.UnsubscribeAsync(1);
            await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_topic_guest").At(t.AddSeconds(1)));
            await first.AssertNoDeltaAsync(1, Quiet);
        }

        // A reconnect: what came while away is in the new snapshot.
        await using var second = await app.ConnectLiveAsync();
        var snapshot = await second.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        await Assert.That(snapshot.Rev).IsEqualTo(1ul);
        await Assert.That(snapshot.GameLog.Rows.Select(r => r.Type)).IsEquivalentTo(new[] { "OnPlayerJoined", "Location" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task The_snapshot_carries_the_newest_rows_up_to_the_cap_and_newer_rows_keep_coming()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        var lines = new List<LogEntry> { GameLog.Location(Here, "Topic World").At(t) };
        for (var i = 0; i < GameLogTopic.Cap + 20; i++) lines.Add(GameLog.Event($"event {i}").At(t.AddSeconds(1 + i)));
        await pc.SendLogAsync([.. lines]);

        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        await Assert.That(snapshot.GameLog.Rows.Count).IsEqualTo(GameLogTopic.Cap);
        await Assert.That(snapshot.GameLog.Rows[0].Data).IsEqualTo($"event {GameLogTopic.Cap + 19}");
        await Assert.That(snapshot.GameLog.Rows.Select(r => r.Type)).DoesNotContain("Location");

        await pc.SendLogAsync(GameLog.Event("newest").At(t.AddSeconds(GameLogTopic.Cap + 30)));
        var delta = await live.DeltaAsync(1);
        await Assert.That(delta.GameLog.Upserts.Select(r => r.Data)).IsEquivalentTo(new[] { "newest" });
        // The row it pushed past the cap is not removed from the clients' copy.
        await Assert.That(delta.GameLog.RemovedKeys).IsEmpty();
    }

    /// <summary>What GET game-log answers for Now Playing's read: the newest Location or VideoPlay row, when it is a play.</summary>
    private static async Task<JsonElement?> RestPlayAsync(VrcxScenario app)
    {
        var rows = (await app.GetJsonAsync(app.AccountPath("game-log?types=Location,VideoPlay&limit=1"))).EnumerateArray().ToArray();
        return rows.Length == 1 && rows[0].GetProperty("type").GetString() == "VideoPlay" ? rows[0] : null;
    }

    /// <summary>The snapshot's video with the deltas received so far applied, as a client keeps it.</summary>
    private static GameLogRow? PlayApplied(TopicSnapshot snapshot, IEnumerable<TopicDelta> deltas)
    {
        var play = snapshot.GameLog.CurrentVideoPlay;
        foreach (var delta in deltas)
            if (delta.GameLog.CurrentVideoPlay is { } changed) play = changed.Row;
        return play;
    }

    private static async Task AssertPlayIsRestAsync(GameLogRow? play, VrcxScenario app)
    {
        var rest = await RestPlayAsync(app);
        await Assert.That(play?.Key).IsEqualTo(rest?.GetProperty("key").GetString());
        if (rest is not { } row) return;
        await Assert.That(play!.VideoUrl).IsEqualTo(row.GetProperty("videoUrl").GetString());
        await Assert.That(play.CreatedAt.ToDateTimeOffset()).IsEqualTo(row.GetProperty("createdAt").GetDateTimeOffset());
        await Assert.That(play.DisplayName).IsEqualTo(row.TryGetProperty("displayName", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() : "");
    }

    // Now Playing reads the newest Location or VideoPlay row however old it is; the topic's rows
    // end at the cap, so the video that plays rides next to them.
    [Test]
    public async Task The_snapshot_carries_the_video_that_plays_even_when_it_is_older_than_the_rows()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        var lines = new List<LogEntry>
        {
            GameLog.Location(Here, "Topic World").At(t),
            GameLog.VideoPlay("https://example.test/long-video", "Guest").At(t.AddSeconds(1)),
        };
        for (var i = 0; i < GameLogTopic.Cap + 20; i++) lines.Add(GameLog.Event($"event {i}").At(t.AddSeconds(2 + i)));
        await pc.SendLogAsync([.. lines]);

        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);

        await Assert.That(snapshot.GameLog.Rows.Select(r => r.Type)).DoesNotContain("VideoPlay");
        await Assert.That(snapshot.GameLog.CurrentVideoPlay.Type).IsEqualTo("VideoPlay");
        await Assert.That(snapshot.GameLog.CurrentVideoPlay.VideoUrl).IsEqualTo("https://example.test/long-video");
        await Assert.That(await RestPlayAsync(app)).IsNotNull();
        await AssertPlayIsRestAsync(snapshot.GameLog.CurrentVideoPlay, app);
    }

    [Test]
    public async Task The_snapshot_carries_no_video_when_the_account_moved_on_after_it_or_played_none()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await using (var first = await app.ConnectLiveAsync())
        {
            var empty = await first.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
            await Assert.That(empty.GameLog.CurrentVideoPlay).IsNull();
            await AssertPlayIsRestAsync(empty.GameLog.CurrentVideoPlay, app);
        }

        await pc.SendLogAsync(
            GameLog.Location(Here, "Topic World").At(t),
            GameLog.VideoPlay("https://example.test/video", "Guest").At(t.AddSeconds(1)),
            GameLog.Location("wrld_topic_next:1~region(eu)", "Next World").At(t.AddSeconds(2)));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);

        await Assert.That(snapshot.GameLog.Rows.Select(r => r.Type)).Contains("VideoPlay");
        await Assert.That(snapshot.GameLog.CurrentVideoPlay).IsNull();
        await AssertPlayIsRestAsync(snapshot.GameLog.CurrentVideoPlay, app);
    }

    [Test]
    public async Task A_video_starting_and_the_account_moving_on_are_deltas_and_other_rows_are_not()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.SendLogAsync(GameLog.Location(Here, "Topic World").At(t));
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        await Assert.That(snapshot.GameLog.CurrentVideoPlay).IsNull();

        // Rows that say nothing of what plays do not repeat it.
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_topic_guest").At(t.AddSeconds(1)), GameLog.Event("hello").At(t.AddSeconds(2)));
        var other = await live.DeltaAsync(1);
        await Assert.That(other.GameLog.CurrentVideoPlay).IsNull();

        await pc.SendLogAsync(GameLog.VideoPlay("https://example.test/one", "Guest").At(t.AddSeconds(3)));
        var started = await live.DeltaAsync(1, d => d.Rev == 3);
        await Assert.That(started.GameLog.Upserts.Select(r => r.Type)).IsEquivalentTo(new[] { "VideoPlay" });
        await Assert.That(started.GameLog.CurrentVideoPlay.Row.VideoUrl).IsEqualTo("https://example.test/one");
        await AssertPlayIsRestAsync(PlayApplied(snapshot, live.Deltas(1)), app);

        // A row after it that is not a move leaves it.
        await pc.SendLogAsync(GameLog.PlayerLeft("Guest", "usr_topic_guest").At(t.AddSeconds(4)));
        var left = await live.DeltaAsync(1, d => d.Rev == 4);
        await Assert.That(left.GameLog.CurrentVideoPlay).IsNull();

        await pc.SendLogAsync(GameLog.VideoPlay("https://example.test/two", "Guest").At(t.AddSeconds(5)));
        var second = await live.DeltaAsync(1, d => d.Rev == 5);
        await Assert.That(second.GameLog.CurrentVideoPlay.Row.VideoUrl).IsEqualTo("https://example.test/two");
        await AssertPlayIsRestAsync(PlayApplied(snapshot, live.Deltas(1)), app);

        // Moving on ends it: the delta says so with no row.
        await pc.SendLogAsync(GameLog.Location("wrld_topic_next:1~region(eu)", "Next World").At(t.AddSeconds(6)));
        var moved = await live.DeltaAsync(1, d => d.Rev == 6);
        await Assert.That(moved.GameLog.CurrentVideoPlay).IsNotNull();
        await Assert.That(moved.GameLog.CurrentVideoPlay.Row).IsNull();
        await Assert.That(PlayApplied(snapshot, live.Deltas(1))).IsNull();
        await AssertPlayIsRestAsync(PlayApplied(snapshot, live.Deltas(1)), app);

        // A video in the new instance, then hiding it from the view.
        await pc.SendLogAsync(GameLog.VideoPlay("https://example.test/three", "Guest").At(t.AddSeconds(7)));
        var third = await live.DeltaAsync(1, d => d.Rev == 7);
        var key = third.GameLog.CurrentVideoPlay.Row.Key;
        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"game-log/{key}"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var hidden = await live.DeltaAsync(1, d => d.Rev == 8);
        await Assert.That(hidden.GameLog.RemovedKeys).IsEquivalentTo(new[] { key });
        await Assert.That(hidden.GameLog.CurrentVideoPlay.Row).IsNull();
        await AssertPlayIsRestAsync(PlayApplied(snapshot, live.Deltas(1)), app);
        await Assert.That(live.Deltas(1).Select(d => d.Rev)).IsEquivalentTo(Enumerable.Range(2, live.Deltas(1).Count).Select(i => (ulong)i), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // The video can be older than the rows, and hiding it changes none of them.
    [Test]
    public async Task Hiding_a_video_older_than_the_rows_clears_it_with_no_row_changing()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = Start();
        await using var pc = await app.ConnectDesktopAsync();
        var lines = new List<LogEntry>
        {
            GameLog.Location(Here, "Topic World").At(t),
            GameLog.VideoPlay("https://example.test/long-video", "Guest").At(t.AddSeconds(1)),
        };
        for (var i = 0; i < GameLogTopic.Cap + 20; i++) lines.Add(GameLog.Event($"event {i}").At(t.AddSeconds(2 + i)));
        await pc.SendLogAsync([.. lines]);
        await using var live = await app.ConnectLiveAsync();
        var snapshot = await live.SubscribeSnapshotAsync(1, GameLogTopic.TopicName, app.AccountId);
        var key = snapshot.GameLog.CurrentVideoPlay.Key;

        await Assert.That((await app.Api.DeleteAsync(app.AccountPath($"game-log/{key}"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var hidden = await live.DeltaAsync(1);
        await Assert.That(hidden.GameLog.Upserts).IsEmpty();
        await Assert.That(hidden.GameLog.RemovedKeys).IsEmpty();
        await Assert.That(hidden.GameLog.CurrentVideoPlay.Row).IsNull();
        await AssertPlayIsRestAsync(PlayApplied(snapshot, live.Deltas(1)), app);
    }
}
