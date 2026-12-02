using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using static VRCX.API.IntegrationTests.Tests.McpTests;
using static VRCX.API.IntegrationTests.Tests.SocialAggregatesTests;

namespace VRCX.API.IntegrationTests.Tests;

// The MCP side of the social aggregates: a tool per aggregate over the same queries as the REST
// endpoints, one way to name a period, user arguments that take a name, a cursor for the feed, and
// the rule that an unbounded feed search has to be asked for. None of it calls VRChat.
public sealed class McpSocialTests
{
    private static readonly ScenarioOptions Enabled = new() { EnableMcp = true };

    private static Dictionary<string, object?> Week(params (string Key, object? Value)[] more)
    {
        var arguments = new Dictionary<string, object?> { ["from"] = Z(At(0, 0)), ["to"] = Z(At(7, 0)) };
        foreach (var (key, value) in more) arguments[key] = value;
        return arguments;
    }

    private static JsonElement Result(JsonElement answer) => answer.GetProperty("result");

    private static List<string> Ids(JsonElement rows) => rows.EnumerateArray().Select(r => r.GetProperty("userId").GetString()!).ToList();

    private static bool Has(JsonElement answer, string property) => answer.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null;

    private static async Task SeedWeekAsync(VrcxScenario app)
    {
        await SeedOwnWeekAsync(app);
        await SeedPresenceAsync(app);
        await using var db = app.CreateDbContext();
        var me = app.AccountId!;
        Person(db, "usr_regular", "Regular");
        // Alice is with the account on Monday and Tuesday, a stranger on Tuesday and Sunday.
        Stay(db, "usr_alice", "wrld_hall:1", At(0, 12), At(0, 13));
        Stay(db, "usr_alice", "wrld_hall:1", At(1, 20), At(1, 20, 30));
        Stay(db, "usr_regular", "wrld_hall:1", At(1, 20), At(1, 20, 10));
        Stay(db, "usr_regular", "wrld_club:1", At(6, 10), At(6, 10, 10));
        // The week before, an evening with Bob that did not repeat.
        Stay(db, me, "wrld_club:1", At(-3, 18), At(-3, 20));
        Stay(db, "usr_bob", "wrld_club:1", At(-3, 18), At(-3, 20));
        db.Notifications.Add(new Notification { Id = "not_mcp_invite", OwnerUserId = me, Type = "invite", Version = 1, SenderUserId = "usr_alice", ReceiverUserId = me, CreatedAt = At(1, 0), FetchedAt = At(1, 0) });
        db.UserStatusChanges.Add(new UserStatusChange { UserId = "usr_bob", ChangedAt = At(2, 0), Status = "busy", PreviousStatus = "active" });
        db.MutualFriendLinks.Add(new MutualFriendLink { OwnerUserId = me, FriendUserId = "usr_alice", MutualUserId = "usr_bob", FetchedAt = Day });
        db.MutualGraphMetas.Add(new MutualGraphMeta { OwnerUserId = me, FriendUserId = "usr_alice", LastFetchedAt = Day });
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task Every_aggregate_tool_answers_from_what_is_stored_with_a_summary_and_caveats_and_calls_nothing()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedWeekAsync(app);
        await using var mcp = await app.ConnectMcpAsync();
        app.Vrchat.ClearRequests();

        var copresence = await CallAsync(mcp, "get_copresence_summary", Week());
        var regulars = await CallAsync(mcp, "get_copresence_summary", Week(("audience", "nonFriends"), ("orderBy", "days")));
        var fading = await CallAsync(mcp, "get_fading_friends", Week());
        var best = await CallAsync(mcp, "get_best_time_to_play", Week());
        var both = await CallAsync(mcp, "get_best_time_to_play", Week(("users", "Alice, usr_bob")));
        var pattern = await CallAsync(mcp, "get_friend_activity_pattern", Week(("user", "usr_alice"), ("utcOffsetMinutes", 180)));
        var mine = await CallAsync(mcp, "get_my_activity", Week());
        var timeline = await CallAsync(mcp, "get_activity_timeline", Week(("bucket", "day")));
        var streaks = await CallAsync(mcp, "get_activity_streaks", Week());
        var invites = await CallAsync(mcp, "get_invite_history", Week());
        var changes = await CallAsync(mcp, "get_friend_changes", Week());
        var recall = await CallAsync(mcp, "recall_encounter", new() { ["name"] = "regu", ["world"] = "club" });
        var companions = await CallAsync(mcp, "get_companions_of", new() { ["user"] = "usr_alice" });
        var circles = await CallAsync(mcp, "get_friend_circles");
        var recap = await CallAsync(mcp, "summarize_social_period", Week());

        foreach (var (name, answer) in new[]
                 {
                     ("copresence", copresence), ("fading", fading), ("best", best), ("pattern", pattern), ("mine", mine), ("timeline", timeline), ("streaks", streaks),
                     ("invites", invites), ("changes", changes), ("recall", recall), ("companions", companions), ("circles", circles), ("recap", recap),
                 })
        {
            await Assert.That(answer.GetProperty("account").GetProperty("id").GetString()).IsEqualTo(app.AccountId).Because(name);
            await Assert.That(Result(answer).GetProperty("summary").GetString()).IsNotEmpty().Because(name);
            await Assert.That(Result(answer).GetProperty("caveats").GetArrayLength()).IsGreaterThan(0).Because(name);
        }

        await Assert.That(Ids(Result(copresence).GetProperty("rows"))[0]).IsEqualTo("usr_alice");
        await Assert.That(Result(copresence).GetProperty("rows")[0].GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(90));
        await Assert.That(Result(copresence).GetProperty("rows")[0].GetProperty("sharedDays").GetInt32()).IsEqualTo(2);
        await Assert.That(Ids(Result(regulars).GetProperty("rows"))).IsEquivalentTo(["usr_regular"]);
        // Two hours with Bob the week before, none this week.
        await Assert.That(Ids(Result(fading).GetProperty("rows"))).IsEquivalentTo(["usr_bob"]);
        await Assert.That(Result(fading).GetProperty("rows")[0].GetProperty("previousTimeMs").GetInt64()).IsEqualTo(Minutes(120));
        await Assert.That(Result(best).GetProperty("best")[0].GetProperty("hour").GetInt32()).IsEqualTo(21);
        await Assert.That(Result(best).GetProperty("rows").GetArrayLength()).IsEqualTo(168);
        await Assert.That(Ids(both.GetProperty("resolvedUsers"))).IsEquivalentTo(["usr_alice", "usr_bob"]);
        await Assert.That(Result(both).GetProperty("best")[0].GetProperty("timesAllOnline").GetInt32()).IsEqualTo(1);
        await Assert.That(pattern.GetProperty("resolvedUser").GetProperty("displayName").GetString()).IsEqualTo("Alice");
        await Assert.That(Result(pattern).GetProperty("onlineMs").GetInt64()).IsEqualTo(Minutes(180));
        await Assert.That(Result(mine).GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(265));
        await Assert.That(Result(mine).GetProperty("topWorlds")[0].GetProperty("worldName").GetString()).IsEqualTo("Hall");
        await Assert.That(Result(timeline).GetProperty("rows").GetArrayLength()).IsEqualTo(5);
        await Assert.That(Result(streaks).GetProperty("streaks").GetProperty("longestStreak").GetInt32()).IsEqualTo(4);
        await Assert.That(Result(invites).GetProperty("rows")[0].GetProperty("invitesReceived").GetInt32()).IsEqualTo(1);
        await Assert.That(Result(changes).GetProperty("rows")[0].GetProperty("statusChanges").GetInt32()).IsEqualTo(1);
        await Assert.That(Ids(Result(recall).GetProperty("rows"))).IsEquivalentTo(["usr_regular"]);
        await Assert.That(Result(recall).GetProperty("rows")[0].GetProperty("isFriend").GetBoolean()).IsFalse();
        await Assert.That(Ids(Result(companions).GetProperty("rows"))).IsEquivalentTo(["usr_regular"]);
        await Assert.That(Result(circles).GetProperty("circles")[0].GetProperty("size").GetInt32()).IsEqualTo(2);
        await Assert.That(Ids(Result(recap).GetProperty("mostTimeWith").GetProperty("rows"))[0]).IsEqualTo("usr_alice");
        await Assert.That(Result(recap).GetProperty("own").GetProperty("totals").GetProperty("sessions").GetInt32()).IsEqualTo(4);

        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task Bad_arguments_fail_with_what_to_pass_instead()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await using var mcp = await app.ConnectMcpAsync();

        var audience = await CallFailingAsync(mcp, "get_copresence_summary", new() { ["audience"] = "enemies" });
        var order = await CallFailingAsync(mcp, "get_copresence_summary", new() { ["orderBy"] = "vibes" });
        var world = await CallFailingAsync(mcp, "get_copresence_summary", new() { ["worldId"] = "The Black Cat" });
        var bucket = await CallFailingAsync(mcp, "get_activity_timeline", new() { ["bucket"] = "fortnight" });
        var nothing = await CallFailingAsync(mcp, "recall_encounter");

        await Assert.That(audience).Contains("nonFriends");
        await Assert.That(order).Contains("time or days");
        await Assert.That(world).Contains("wrld_");
        await Assert.That(bucket).Contains("day, week, month or year");
        await Assert.That(nothing).Contains("at least one");
    }

    [Test]
    public async Task One_time_window_argument_is_taken_everywhere_and_calendar_periods_follow_the_offset()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await using var mcp = await app.ConnectMcpAsync();
        var now = app.Time.GetUtcNow();

        async Task<(DateTimeOffset From, DateTimeOffset To)> WindowAsync(string tool, Dictionary<string, object?> arguments)
        {
            var window = Result(await CallAsync(mcp, tool, arguments)).GetProperty("window");
            return (window.GetProperty("from").GetDateTimeOffset(), window.GetProperty("to").GetDateTimeOffset());
        }

        var week = await WindowAsync("get_my_activity", new() { ["timeWindow"] = "7d" });
        var month = await WindowAsync("get_copresence_summary", new() { ["timeWindow"] = "30d" });
        var thisWeek = await WindowAsync("get_fading_friends", new() { ["timeWindow"] = "this week", ["utcOffsetMinutes"] = 120 });
        var lastMonth = await WindowAsync("get_invite_history", new() { ["timeWindow"] = "last month", ["utcOffsetMinutes"] = -300 });
        var year = await WindowAsync("get_activity_timeline", new() { ["timeWindow"] = "2026", ["bucket"] = "month" });
        var october = await WindowAsync("get_best_time_to_play", new() { ["timeWindow"] = "2026-10", ["utcOffsetMinutes"] = 120 });
        var instants = await WindowAsync("get_friend_changes", new() { ["from"] = "2026-03-01T00:00:00Z", ["to"] = "2026-03-08T00:00:00Z" });
        var fallback = await WindowAsync("summarize_social_period", new());
        var everything = await WindowAsync("get_activity_streaks", new());
        var bad = await CallFailingAsync(mcp, "get_my_activity", new() { ["timeWindow"] = "whenever" });
        var both = await CallFailingAsync(mcp, "get_my_activity", new() { ["timeWindow"] = "7d", ["from"] = "2026-03-01T00:00:00Z" });

        await Assert.That((week.To - week.From).TotalDays).IsEqualTo(7);
        await Assert.That((now - week.To).Duration()).IsLessThan(TimeSpan.FromMinutes(1));
        await Assert.That((month.To - month.From).TotalDays).IsEqualTo(30);
        // This week began on a Monday at midnight, two hours east of UTC.
        var monday = thisWeek.From.ToOffset(TimeSpan.FromHours(2));
        await Assert.That(monday.DayOfWeek).IsEqualTo(DayOfWeek.Monday);
        await Assert.That(monday.TimeOfDay).IsEqualTo(TimeSpan.Zero);
        await Assert.That((now - thisWeek.From).TotalDays).IsLessThan(7).And.IsGreaterThanOrEqualTo(0);
        // Last month runs from a first of the month to the next, at midnight five hours west.
        var first = lastMonth.From.ToOffset(TimeSpan.FromHours(-5));
        var next = lastMonth.To.ToOffset(TimeSpan.FromHours(-5));
        await Assert.That(first.Day).IsEqualTo(1);
        await Assert.That(next.Day).IsEqualTo(1);
        await Assert.That(first.TimeOfDay).IsEqualTo(TimeSpan.Zero);
        await Assert.That(first.AddMonths(1)).IsEqualTo(next);
        await Assert.That(next <= now && now < next.AddMonths(1)).IsTrue();
        await Assert.That(year.From).IsEqualTo(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(year.To).IsEqualTo(new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(october.From).IsEqualTo(new DateTimeOffset(2026, 9, 30, 22, 0, 0, TimeSpan.Zero));
        await Assert.That(october.To).IsEqualTo(new DateTimeOffset(2026, 10, 31, 22, 0, 0, TimeSpan.Zero));
        await Assert.That(instants.From).IsEqualTo(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        await Assert.That(instants.To).IsEqualTo(new DateTimeOffset(2026, 3, 8, 0, 0, 0, TimeSpan.Zero));
        await Assert.That((fallback.To - fallback.From).TotalDays).IsEqualTo(30);
        await Assert.That(everything.From).IsEqualTo(DateTimeOffset.UnixEpoch);
        await Assert.That(bad).Contains("whenever").And.Contains("this week");
        await Assert.That(both).Contains("not both");
    }

    [Test]
    public async Task The_older_tools_take_the_time_window_too_and_keep_their_from_to_and_days()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedWeekAsync(app);
        await using var mcp = await app.ConnectMcpAsync();

        var sessionsInWindow = await CallAsync(mcp, "get_game_sessions", new() { ["timeWindow"] = "2026-01-05", ["limit"] = 50 });
        var sessionsEastOfUtc = await CallAsync(mcp, "get_game_sessions", new() { ["timeWindow"] = "2026-01-08", ["utcOffsetMinutes"] = 60, ["limit"] = 50 });
        var sessionsFromTo = await CallAsync(mcp, "get_game_sessions", new() { ["from"] = Z(At(0, 0)), ["to"] = Z(At(1, 0)), ["limit"] = 50 });
        var feedInWindow = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["types"] = "Status" });
        var feedOutside = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-02", ["types"] = "Status" });
        var feedFromTo = await CallAsync(mcp, "search_feed", new() { ["from"] = Z(At(0, 0)), ["to"] = Z(At(7, 0)), ["types"] = "Status" });
        var hotDays = await CallAsync(mcp, "get_hot_worlds", new() { ["days"] = 14 });
        var hotWindow = await CallAsync(mcp, "get_hot_worlds", new() { ["timeWindow"] = "7d" });
        var hotPast = await CallFailingAsync(mcp, "get_hot_worlds", new() { ["timeWindow"] = "last month" });

        // Monday's two stays; and the stay that began at 23:30 UTC on Wednesday is Thursday's an hour east.
        await Assert.That(sessionsInWindow.GetProperty("sessions").GetArrayLength()).IsEqualTo(2);
        await Assert.That(sessionsEastOfUtc.GetProperty("sessions").GetArrayLength()).IsEqualTo(1);
        await Assert.That(sessionsFromTo.GetProperty("sessions").GetArrayLength()).IsEqualTo(2);
        await Assert.That(feedInWindow.GetProperty("items").GetArrayLength()).IsEqualTo(1);
        await Assert.That(feedOutside.GetProperty("items").GetArrayLength()).IsEqualTo(0);
        await Assert.That(feedFromTo.GetProperty("items").GetArrayLength()).IsEqualTo(1);
        await Assert.That(hotDays.GetProperty("days").GetInt32()).IsEqualTo(14);
        await Assert.That(hotWindow.GetProperty("days").GetInt32()).IsEqualTo(7);
        await Assert.That(hotPast).Contains("ends now");
    }

    private static async Task SeedNamesAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        var hall = World(db, "wrld_hall", "Hall");
        Friend(db, app.AccountId!, "usr_alice", "Alice", 1);
        Person(db, "usr_alicia", "Alicia");
        Person(db, "usr_sam_often", "Sam Often");
        Person(db, "usr_sam_once", "Sam Once");
        Person(db, "usr_kim_a", "Kim");
        Person(db, "usr_kim_b", "Kim");
        Person(db, "usr_solo", "Solo Traveller");
        for (var day = 0; day < 3; day++)
        {
            Stay(db, app.AccountId!, hall, At(day, 12), At(day, 13));
            Stay(db, "usr_sam_often", hall, At(day, 12), At(day, 12, 30));
        }
        Stay(db, "usr_sam_once", hall, At(0, 12, 30), At(0, 13));
        Stay(db, "usr_kim_a", hall, At(1, 12), At(1, 12, 30));
        Stay(db, "usr_kim_b", hall, At(2, 12), At(2, 12, 30));
        Stay(db, "usr_alice", hall, At(0, 12), At(0, 12, 30));
        Online(db, "usr_alice", At(0, 20), At(0, 22));
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task A_name_resolves_by_itself_when_one_candidate_stands_out()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedNamesAsync(app);
        await using var mcp = await app.ConnectMcpAsync();
        app.Vrchat.ClearRequests();

        // One candidate has exactly this name.
        var exact = await CallAsync(mcp, "get_user", new() { ["userId"] = "alicia" });
        // Two fit "ali"; one of them is a friend.
        var friend = await CallAsync(mcp, "get_user", new() { ["userId"] = "ali" });
        // Two fit "sam", neither a friend; the game log saw one of them three times as often.
        var often = await CallAsync(mcp, "get_user_history", new() { ["userId"] = "sam" });
        // Only one stored user fits at all.
        var only = await CallAsync(mcp, "get_companions_of", new() { ["user"] = "solo trav" });
        var byId = await CallAsync(mcp, "get_user", new() { ["userId"] = "usr_kim_b" });
        var pattern = await CallAsync(mcp, "get_friend_activity_pattern", Week(("user", "Alice")));
        var mutuals = await CallAsync(mcp, "get_mutual_friends", new() { ["userId"] = "alice" });
        var changes = await CallAsync(mcp, "get_friend_changes", Week(("user", "ALICE")));
        var with = await CallAsync(mcp, "recall_encounter", new() { ["withUser"] = "sam" });
        var feed = await CallAsync(mcp, "search_feed", new() { ["user"] = "Alice" });

        await Assert.That(exact.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_alicia");
        await Assert.That(exact.GetProperty("resolvedUser").GetProperty("matchedOn").GetString()).IsEqualTo("name");
        await Assert.That(exact.GetProperty("id").GetString()).IsEqualTo("usr_alicia");
        await Assert.That(Has(exact, "needsDisambiguation")).IsFalse();
        await Assert.That(friend.GetProperty("id").GetString()).IsEqualTo("usr_alice");
        await Assert.That(friend.GetProperty("resolvedUser").GetProperty("isFriend").GetBoolean()).IsTrue();
        await Assert.That(often.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_sam_often");
        await Assert.That(often.GetProperty("userId").GetString()).IsEqualTo("usr_sam_often");
        await Assert.That(only.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_solo");
        await Assert.That(byId.GetProperty("resolvedUser").GetProperty("matchedOn").GetString()).IsEqualTo("id");
        await Assert.That(byId.GetProperty("displayName").GetString()).IsEqualTo("Kim");
        await Assert.That(pattern.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_alice");
        await Assert.That(Result(pattern).GetProperty("onlineMs").GetInt64()).IsEqualTo(Minutes(120));
        await Assert.That(mutuals.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_alice");
        await Assert.That(mutuals.GetProperty("userId").GetString()).IsEqualTo("usr_alice");
        await Assert.That(changes.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_alice");
        await Assert.That(with.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_sam_often");
        await Assert.That(feed.GetProperty("resolvedUser").GetProperty("userId").GetString()).IsEqualTo("usr_alice");
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    public async Task A_name_that_fits_several_users_alike_answers_with_the_candidates_and_one_that_fits_none_fails()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedNamesAsync(app);
        await using var mcp = await app.ConnectMcpAsync();

        // Two users are called Kim, neither is a friend, and each was seen once.
        var user = await CallAsync(mcp, "get_user", new() { ["userId"] = "Kim" });
        var history = await CallAsync(mcp, "get_user_history", new() { ["userId"] = "kim" });
        var mutuals = await CallAsync(mcp, "get_mutual_friends", new() { ["userId"] = "kim" });
        var companions = await CallAsync(mcp, "get_companions_of", new() { ["user"] = "kim" });
        var pattern = await CallAsync(mcp, "get_friend_activity_pattern", new() { ["user"] = "kim" });
        var best = await CallAsync(mcp, "get_best_time_to_play", new() { ["users"] = "Alice, kim" });
        var recall = await CallAsync(mcp, "recall_encounter", new() { ["withUser"] = "kim" });
        var feed = await CallAsync(mcp, "search_feed", new() { ["user"] = "kim" });
        var changes = await CallAsync(mcp, "get_friend_changes", Week(("user", "kim")));
        var none = await CallFailingAsync(mcp, "get_user", new() { ["userId"] = "Nobody At All" });
        var unknownId = await CallFailingAsync(mcp, "get_user", new() { ["userId"] = "usr_never_seen" });

        foreach (var (name, answer) in new[] { ("user", user), ("history", history), ("mutuals", mutuals), ("companions", companions), ("pattern", pattern), ("best", best), ("recall", recall), ("feed", feed), ("changes", changes) })
        {
            var choice = answer.GetProperty("needsDisambiguation");
            await Assert.That(choice.GetProperty("query").GetString()!.ToLowerInvariant()).IsEqualTo("kim").Because(name);
            await Assert.That(Ids(choice.GetProperty("candidates")).Order().ToList()).IsEquivalentTo(["usr_kim_a", "usr_kim_b"]).Because(name);
            await Assert.That(Has(answer, "resolvedUser")).IsFalse().Because(name);
        }
        var candidates = user.GetProperty("needsDisambiguation").GetProperty("candidates");
        var kimB = candidates.EnumerateArray().Single(c => c.GetProperty("userId").GetString() == "usr_kim_b");
        await Assert.That(kimB.GetProperty("encounterCount").GetInt32()).IsEqualTo(1);
        await Assert.That(kimB.GetProperty("lastSeen").GetDateTimeOffset()).IsEqualTo(At(2, 12, 30));
        await Assert.That(kimB.GetProperty("isFriend").GetBoolean()).IsFalse();
        // Nothing was read for the name, so there is no user in the answer.
        await Assert.That(Has(user, "id")).IsFalse();
        await Assert.That(Has(companions, "result")).IsFalse();
        await Assert.That(none).Contains("No stored user matches");
        await Assert.That(unknownId).Contains("never seen");
    }

    private static async Task SeedFeedAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        Friend(db, app.AccountId!, "usr_alice", "Alice", 1);
        Friend(db, app.AccountId!, "usr_bob", "Bob", 2);
        for (var i = 0; i < 9; i++)
        {
            var who = i % 3 == 0 ? "usr_bob" : "usr_alice";
            // Each pair shares its instant, and the two tables number their rows alike: a tie the cursor has to keep apart.
            db.UserStatusChanges.Add(new UserStatusChange { UserId = who, ChangedAt = At(0, 12 + i), Status = "busy", StatusDescription = $"status {i}", PreviousStatus = "active" });
            db.UserBioChanges.Add(new UserBioChange { UserId = who, ChangedAt = At(0, 12 + i), Bio = $"bio {i}", PreviousBio = "" });
        }
        await db.SaveChangesAsync();
    }

    private static string Key(JsonElement row) => $"{row.GetProperty("type").GetString()}@{row.GetProperty("at").GetDateTimeOffset():O}";

    [Test]
    public async Task The_feed_continues_from_a_cursor_and_offset_still_works()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedFeedAsync(app);
        await using var mcp = await app.ConnectMcpAsync();

        var whole = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["limit"] = 200 });
        var expected = whole.GetProperty("items").EnumerateArray().Select(Key).ToList();

        var byCursor = new List<string>();
        string? cursor = null;
        var pages = 0;
        do
        {
            var arguments = new Dictionary<string, object?> { ["timeWindow"] = "2026-01", ["limit"] = 4 };
            if (cursor is not null) arguments["cursor"] = cursor;
            var page = await CallAsync(mcp, "search_feed", arguments);
            byCursor.AddRange(page.GetProperty("items").EnumerateArray().Select(Key));
            cursor = Has(page, "nextCursor") ? page.GetProperty("nextCursor").GetString() : null;
            await Assert.That(page.GetProperty("truncated").GetBoolean()).IsEqualTo(cursor is not null);
            // A page after a cursor is not a page by offset, so it names no next offset.
            if (pages > 0) await Assert.That(Has(page, "nextOffset")).IsFalse();
            pages++;
        } while (cursor is not null && pages < 20);

        var first = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["limit"] = 4 });
        var second = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["limit"] = 4, ["offset"] = first.GetProperty("nextOffset").GetInt32() });
        var onlyBob = await CallAsync(mcp, "search_feed", new() { ["user"] = "usr_bob", ["limit"] = 200 });
        var badCursor = await CallFailingAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["cursor"] = "page two please" });
        var bothWays = await CallFailingAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["cursor"] = first.GetProperty("nextCursor").GetString(), ["offset"] = 4 });

        await Assert.That(expected.Count).IsEqualTo(18);
        await Assert.That(expected.Distinct().Count()).IsEqualTo(18);
        // Every row once, in the feed's order, over five pages of four.
        await Assert.That(string.Join("\n", byCursor)).IsEqualTo(string.Join("\n", expected));
        await Assert.That(pages).IsEqualTo(5);
        await Assert.That(string.Join("\n", second.GetProperty("items").EnumerateArray().Select(Key))).IsEqualTo(string.Join("\n", expected.Skip(4).Take(4)));
        await Assert.That(onlyBob.GetProperty("items").GetArrayLength()).IsEqualTo(6);
        await Assert.That(onlyBob.GetProperty("items").EnumerateArray().All(r => r.GetProperty("userId").GetString() == "usr_bob")).IsTrue();
        await Assert.That(badCursor).Contains("nextCursor");
        await Assert.That(bothWays).Contains("not both");
    }

    [Test]
    public async Task A_page_after_a_cursor_reads_one_page_however_deep_it_is()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedFeedAsync(app);
        await using var mcp = await app.ConnectMcpAsync();
        var first = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["types"] = "Status", ["limit"] = 2 });
        var second = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["types"] = "Status", ["limit"] = 2, ["cursor"] = first.GetProperty("nextCursor").GetString() });

        app.Sql.Reset();
        await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["types"] = "Status", ["limit"] = 2, ["cursor"] = second.GetProperty("nextCursor").GetString() });
        var afterCursor = app.Sql.Commands.Single(c => c.Contains("user_status_changes", StringComparison.Ordinal));
        app.Sql.Reset();
        await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "2026-01", ["types"] = "Status", ["limit"] = 2, ["offset"] = 4 });
        var byOffset = app.Sql.Commands.Single(c => c.Contains("user_status_changes", StringComparison.Ordinal));

        // The cursor is a condition on the rows' time and id; the offset is only a larger limit.
        await Assert.That(afterCursor).Contains(".id < ");
        await Assert.That(byOffset).DoesNotContain(".id < ");
    }

    [Test]
    public async Task An_unbounded_feed_search_has_to_be_asked_for()
    {
        await using var app = await VrcxScenario.StartAsync(Enabled);
        await app.LoginAsync();
        await SeedFeedAsync(app);
        await using var mcp = await app.ConnectMcpAsync();

        var unbounded = await CallFailingAsync(mcp, "search_feed");
        var searchOnly = await CallFailingAsync(mcp, "search_feed", new() { ["search"] = "busy", ["types"] = "Status" });
        // An upper bound alone still reads everything before it.
        var toOnly = await CallFailingAsync(mcp, "search_feed", new() { ["to"] = Z(At(7, 0)) });
        var onPurpose = await CallAsync(mcp, "search_feed", new() { ["allHistory"] = true });
        var byUser = await CallAsync(mcp, "search_feed", new() { ["user"] = "usr_alice" });
        var byFrom = await CallAsync(mcp, "search_feed", new() { ["from"] = Z(At(0, 0)) });
        var byWindow = await CallAsync(mcp, "search_feed", new() { ["timeWindow"] = "all" });

        await Assert.That(unbounded).Contains("allHistory=true").And.Contains("timeWindow").And.Contains("user");
        await Assert.That(searchOnly).Contains("allHistory=true");
        await Assert.That(toOnly).Contains("allHistory=true");
        await Assert.That(onPurpose.GetProperty("items").GetArrayLength()).IsEqualTo(18);
        await Assert.That(byUser.GetProperty("items").GetArrayLength()).IsEqualTo(12);
        await Assert.That(byFrom.GetProperty("items").GetArrayLength()).IsEqualTo(18);
        await Assert.That(byWindow.GetProperty("items").GetArrayLength()).IsEqualTo(18);
    }
}
