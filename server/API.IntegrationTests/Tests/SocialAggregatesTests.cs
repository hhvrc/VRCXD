using System.Net;
using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The social aggregates (Common/Features/Activity) behind the Activity page and the MCP tools:
// time with other players is the overlap of their stay with the account's own, cut to the window;
// local hours, weekdays and days follow the caller's UTC offset; and one account never counts what
// another account's PC logged.
public sealed class SocialAggregatesTests
{
    // A Monday.
    internal static readonly DateTimeOffset Day = new(2026, 1, 5, 0, 0, 0, TimeSpan.Zero);

    internal static DateTimeOffset At(int day, int hour, int minute = 0) => Day.AddDays(day).AddHours(hour).AddMinutes(minute);

    internal static string Z(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);

    private static string Between(DateTimeOffset from, DateTimeOffset to, int offset = 0) => $"from={Z(from)}&to={Z(to)}&utcOffsetMinutes={offset}";

    internal static void Person(VrcxContext db, string id, string name) =>
        db.Users.Add(new User { Id = id, DisplayName = name, FirstSeenAt = Day, UpdatedAt = Day });

    internal static void Friend(VrcxContext db, string accountId, string id, string name, int number = 1)
    {
        Person(db, id, name);
        db.Friendships.Add(new Friendship { OwnerUserId = accountId, FriendUserId = id, FriendNumber = number, StartedAt = Day.AddYears(-1), LastConfirmedAt = Day });
    }

    /// <summary>A world with one instance, <c>{id}:1</c>.</summary>
    internal static string World(VrcxContext db, string id, string name)
    {
        db.Worlds.Add(new World { Id = id, Name = name, FirstSeenAt = Day, UpdatedAt = Day });
        db.Instances.Add(new Instance { Location = id + ":1", WorldId = id, InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = Day });
        return id + ":1";
    }

    internal static void Stay(VrcxContext db, string userId, string location, DateTimeOffset joined, DateTimeOffset? left) =>
        db.InstanceVisits.Add(new InstanceVisit { UserId = userId, InstanceLocation = location, JoinedAt = joined, LeftAt = left, Source = VisitSource.GameLog });

    internal static void Online(VrcxContext db, string userId, DateTimeOffset from, DateTimeOffset to)
    {
        db.PresenceEvents.Add(new PresenceEvent { UserId = userId, At = from, Kind = PresenceKind.Online, PreviousState = UserState.Offline });
        db.PresenceEvents.Add(new PresenceEvent { UserId = userId, At = to, Kind = PresenceKind.Offline, PreviousState = UserState.Online });
    }

    private static JsonElement Row(JsonElement result, string userId, string list = "rows") =>
        result.GetProperty(list).EnumerateArray().Single(r => r.GetProperty("userId").GetString() == userId);

    private static List<string> Ids(JsonElement result, string list = "rows") =>
        result.GetProperty(list).EnumerateArray().Select(r => r.GetProperty("userId").GetString()!).ToList();

    private static List<string> Set(JsonElement result, string list = "rows") => Ids(result, list).Order(StringComparer.Ordinal).ToList();

    private static string Caveats(JsonElement result) => string.Join(" | ", result.GetProperty("caveats").EnumerateArray().Select(c => c.GetString()));

    internal static long Minutes(int minutes) => minutes * 60_000L;

    private static long Bucket(JsonElement buckets, string key) =>
        buckets.EnumerateArray().Where(b => b.GetProperty("key").GetString() == key).Select(b => b.GetProperty("timeMs").GetInt64()).SingleOrDefault();

    private static JsonElement Cell(JsonElement result, int weekday, int hour) =>
        result.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("weekday").GetInt32() == weekday && r.GetProperty("hour").GetInt32() == hour);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Time_together_is_the_overlap_with_the_accounts_own_stay_not_the_other_players_whole_stay(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            Friend(db, app.AccountId!, "usr_pal", "Pal");
            Person(db, "usr_stranger", "Stranger");
            Person(db, "usr_late", "Late");
            Stay(db, app.AccountId!, hall, At(0, 12), At(0, 13));
            // There half an hour before the account and half an hour with it.
            Stay(db, "usr_pal", hall, At(0, 11, 30), At(0, 12, 30));
            // The same stay stored twice by a replayed log is one stay.
            Stay(db, "usr_pal", hall, At(0, 11, 30), At(0, 12, 30));
            // Stayed on for an hour after the account left.
            Stay(db, "usr_stranger", hall, At(0, 12, 45), At(0, 14));
            // Came after the account had left.
            Stay(db, "usr_late", hall, At(0, 13, 30), At(0, 14));
            await db.SaveChangesAsync();
        }
        app.Vrchat.ClearRequests();

        var day = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(0, 0), At(1, 0))));

        await Assert.That(Set(day)).IsEquivalentTo(["usr_pal", "usr_stranger"]);
        await Assert.That(day.GetProperty("total").GetInt32()).IsEqualTo(2);
        var pal = Row(day, "usr_pal");
        await Assert.That(pal.GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(30));
        await Assert.That(pal.GetProperty("isFriend").GetBoolean()).IsTrue();
        await Assert.That(pal.GetProperty("sharedDays").GetInt32()).IsEqualTo(1);
        await Assert.That(pal.GetProperty("encounters").GetInt32()).IsEqualTo(1);
        await Assert.That(pal.GetProperty("lastSeenTogether").GetDateTimeOffset()).IsEqualTo(At(0, 12, 30));
        var stranger = Row(day, "usr_stranger");
        await Assert.That(stranger.GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(15));
        await Assert.That(stranger.GetProperty("isFriend").GetBoolean()).IsFalse();
        // Together until the account left, not until the stranger did.
        await Assert.That(stranger.GetProperty("lastSeenTogether").GetDateTimeOffset()).IsEqualTo(At(0, 13));
        await Assert.That(day.GetProperty("summary").GetString()).Contains("Pal");
        await Assert.That(Caveats(day)).Contains("game log observed");
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_window_cuts_time_together_at_both_ends(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            Person(db, "usr_pal", "Pal");
            Person(db, "usr_stranger", "Stranger");
            Stay(db, app.AccountId!, hall, At(0, 12), At(0, 13));
            Stay(db, "usr_pal", hall, At(0, 12), At(0, 12, 30));
            Stay(db, "usr_stranger", hall, At(0, 12, 45), At(0, 13));
            // With the account, but gone before the window opens or there only after it closes.
            Person(db, "usr_early", "Early");
            Person(db, "usr_late", "Late");
            Stay(db, "usr_early", hall, At(0, 12), At(0, 12, 10));
            Stay(db, "usr_late", hall, At(0, 12, 55), At(0, 13));
            await db.SaveChangesAsync();
        }

        var inside = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(0, 12, 15), At(0, 12, 50))));
        var before = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(-1, 0), At(0, 12))));
        var after = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(0, 13, 1), At(1, 0))));

        await Assert.That(Set(inside)).IsEquivalentTo(["usr_pal", "usr_stranger"]);
        await Assert.That(Row(inside, "usr_pal").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(15));
        await Assert.That(Row(inside, "usr_stranger").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(5));
        // A window that ends as the stays begin holds none of their time.
        await Assert.That(before.GetProperty("rows").EnumerateArray().Sum(r => r.GetProperty("timeMs").GetInt64())).IsEqualTo(0);
        await Assert.That(after.GetProperty("rows").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_audience_the_world_and_the_order_narrow_the_ranking(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            var club = World(db, "wrld_club", "Club");
            Friend(db, app.AccountId!, "usr_pal", "Pal");
            Person(db, "usr_regular", "Regular");
            // One long evening with the friend, in two worlds.
            Stay(db, app.AccountId!, hall, At(0, 12), At(0, 15));
            Stay(db, "usr_pal", hall, At(0, 12), At(0, 15));
            Stay(db, app.AccountId!, club, At(0, 16), At(0, 17));
            Stay(db, "usr_pal", club, At(0, 16), At(0, 16, 20));
            // Ten minutes with the same stranger on three days.
            for (var day = 1; day <= 3; day++)
            {
                Stay(db, app.AccountId!, club, At(day, 20), At(day, 21));
                Stay(db, "usr_regular", club, At(day, 20), At(day, 20, 10));
            }
            await db.SaveChangesAsync();
        }
        var week = Between(At(0, 0), At(7, 0));

        var byTime = await app.GetJsonAsync(app.AccountPath("social/copresence?" + week));
        var byDays = await app.GetJsonAsync(app.AccountPath("social/copresence?orderBy=days&" + week));
        var friends = await app.GetJsonAsync(app.AccountPath("social/copresence?audience=friends&" + week));
        var others = await app.GetJsonAsync(app.AccountPath("social/copresence?audience=nonFriends&orderBy=days&" + week));
        var inClub = await app.GetJsonAsync(app.AccountPath("social/copresence?worldId=wrld_club&" + week));
        var bad = await app.Api.GetAsync(app.AccountPath("social/copresence?audience=enemies&" + week));
        // orderBy reads as get_copresence_summary reads it: sharedDays is days, and a name it does
        // not know is refused rather than ranked by time.
        var bySharedDays = await app.GetJsonAsync(app.AccountPath("social/copresence?orderBy=sharedDays&" + week));
        var badOrder = await app.Api.GetAsync(app.AccountPath("social/copresence?orderBy=loudest&" + week));

        await Assert.That(Set(byTime)).IsEquivalentTo(["usr_pal", "usr_regular"]);
        await Assert.That(Ids(byTime)[0]).IsEqualTo("usr_pal");
        await Assert.That(Ids(byDays)[0]).IsEqualTo("usr_regular");
        await Assert.That(Row(byDays, "usr_regular").GetProperty("sharedDays").GetInt32()).IsEqualTo(3);
        await Assert.That(Set(friends)).IsEquivalentTo(["usr_pal"]);
        await Assert.That(Set(others)).IsEquivalentTo(["usr_regular"]);
        await Assert.That(others.GetProperty("total").GetInt32()).IsEqualTo(1);
        await Assert.That(Row(inClub, "usr_pal").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(20));
        await Assert.That(Row(inClub, "usr_regular").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(30));
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(Ids(bySharedDays)[0]).IsEqualTo("usr_regular");
        await Assert.That(badOrder.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_utc_offset_decides_which_day_a_meeting_falls_on(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            Person(db, "usr_pal", "Pal");
            // Either side of midnight UTC.
            Stay(db, app.AccountId!, hall, At(0, 23), At(0, 23, 50));
            Stay(db, "usr_pal", hall, At(0, 23), At(0, 23, 50));
            Stay(db, app.AccountId!, hall, At(1, 0, 10), At(1, 1));
            Stay(db, "usr_pal", hall, At(1, 0, 10), At(1, 1));
            await db.SaveChangesAsync();
        }

        var utc = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(0, 0), At(2, 0))));
        var east = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(0, 0), At(2, 0), 60)));
        var west = await app.GetJsonAsync(app.AccountPath("social/copresence?" + Between(At(0, 0), At(2, 0), -120)));

        await Assert.That(Row(utc, "usr_pal").GetProperty("sharedDays").GetInt32()).IsEqualTo(2);
        // An hour east both meetings are after midnight; two hours west both are before it.
        await Assert.That(Row(east, "usr_pal").GetProperty("sharedDays").GetInt32()).IsEqualTo(1);
        await Assert.That(Row(west, "usr_pal").GetProperty("sharedDays").GetInt32()).IsEqualTo(1);
        await Assert.That(Row(east, "usr_pal").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(100));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task One_account_does_not_count_what_another_accounts_pc_logged(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        const string Second = "usr_second_account";
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            Person(db, "usr_pal", "Pal");
            Person(db, Second, "Second");
            db.Accounts.Add(new Account { UserId = Second, LoggedInAt = Day });
            // The first account met Pal for ten minutes on Monday.
            Stay(db, app.AccountId!, hall, At(0, 12), At(0, 13));
            Stay(db, "usr_pal", hall, At(0, 12), At(0, 12, 10));
            // The second account's PC logged Pal in the same instance for an hour on Wednesday.
            Stay(db, Second, hall, At(2, 12), At(2, 13));
            Stay(db, "usr_pal", hall, At(2, 12), At(2, 13));
            await db.SaveChangesAsync();
        }
        var week = Between(At(0, 0), At(7, 0));

        var first = await app.GetJsonAsync(app.AccountPath("social/copresence?" + week));
        var second = await app.GetJsonAsync($"/1/accounts/{Second}/social/copresence?" + week);
        var firstOwn = await app.GetJsonAsync(app.AccountPath("social/me?" + week));
        var recall = await app.GetJsonAsync(app.AccountPath("social/recall?name=pal&" + week));
        var summary = await app.GetJsonAsync(app.AccountPath("social/summary?" + week));

        await Assert.That(Row(first, "usr_pal").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(10));
        await Assert.That(Row(first, "usr_pal").GetProperty("sharedDays").GetInt32()).IsEqualTo(1);
        await Assert.That(Row(second, "usr_pal").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(60));
        // The other account in the same instance is a player like any other, and it was not there with the first.
        await Assert.That(Ids(first)).DoesNotContain(Second);
        await Assert.That(firstOwn.GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(60));
        await Assert.That(Row(recall, "usr_pal").GetProperty("encounters").GetInt32()).IsEqualTo(1);
        await Assert.That(Row(summary.GetProperty("mostTimeWith"), "usr_pal").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(10));
    }

    [Test]
    public async Task Concurrent_clients_keep_both_visits_but_only_count_elapsed_playtime_once()
    {
        var now = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { StartTime = now });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            var park = World(db, "wrld_park", "Park");
            Stay(db, app.AccountId!, hall, now.AddMinutes(-60), null);
            Stay(db, app.AccountId!, park, now.AddMinutes(-40), now.AddMinutes(-20));
            db.GameLogClients.Add(new GameLogClient
            {
                ClientId = "pc", FirstSeenAt = now, LastSeenAt = now,
                OpenLogs = [new OpenGameLog { AccountId = app.AccountId, Location = hall, FileName = "first.txt" }],
            });
            await db.SaveChangesAsync();
        }
        var own = await app.GetJsonAsync(app.AccountPath("social/me?" + Between(now.AddDays(-1), now)));
        var totals = own.GetProperty("totals");
        await Assert.That(totals.GetProperty("visits").GetInt32()).IsEqualTo(2);
        await Assert.That(totals.GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(own.GetProperty("byHour"), "11")).IsEqualTo(Minutes(60));
        await Assert.That(own.GetProperty("topWorlds")[0].GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(60));
    }

    [Test]
    public async Task A_stay_still_open_counts_up_to_now()
    {
        // Midday, so the half hour before now is the same UTC day: a stay that began yesterday and is
        // still open is a streak of two days, which is what this found when it ran just after midnight.
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { StartTime = new DateTimeOffset(2026, 6, 10, 12, 0, 0, TimeSpan.Zero) });
        await app.LoginAsync();
        var now = app.Time.GetUtcNow();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            Person(db, "usr_pal", "Pal");
            Stay(db, app.AccountId!, hall, now.AddMinutes(-30), null);
            Stay(db, "usr_pal", hall, now.AddMinutes(-20), null);
            await db.SaveChangesAsync();
        }

        var today = await app.GetJsonAsync(app.AccountPath("social/copresence?window=7d"));
        var own = await app.GetJsonAsync(app.AccountPath("social/me?window=7d"));

        await Assert.That(Row(today, "usr_pal").GetProperty("timeMs").GetInt64()).IsGreaterThanOrEqualTo(Minutes(19)).And.IsLessThanOrEqualTo(Minutes(22));
        await Assert.That(own.GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsGreaterThanOrEqualTo(Minutes(29)).And.IsLessThanOrEqualTo(Minutes(32));
        await Assert.That(own.GetProperty("streaks").GetProperty("currentStreak").GetInt32()).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Fading_friends_are_those_with_less_time_than_in_the_window_before(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            Friend(db, app.AccountId!, "usr_fade", "Fade", 1);
            Friend(db, app.AccountId!, "usr_gone", "Gone", 2);
            Friend(db, app.AccountId!, "usr_brief", "Brief", 3);
            Friend(db, app.AccountId!, "usr_grow", "Grow", 4);
            Person(db, "usr_other", "Other");
            void Both(string userId, DateTimeOffset from, DateTimeOffset to)
            {
                Stay(db, app.AccountId!, hall, from, to);
                Stay(db, userId, hall, from, to);
            }
            // The week before: days 0 to 6. The week asked about: days 7 to 13.
            Both("usr_fade", At(1, 12), At(1, 14));
            // A stay over the boundary gives each week its own hour.
            Both("usr_fade", At(6, 23), At(7, 1));
            Both("usr_fade", At(8, 12), At(8, 12, 30));
            Both("usr_gone", At(2, 12), At(2, 15));
            // Ten minutes once is noise, not a friendship fading.
            Both("usr_brief", At(3, 12), At(3, 12, 10));
            Both("usr_grow", At(4, 12), At(4, 13));
            Both("usr_grow", At(9, 12), At(9, 14));
            // Not a friend.
            Both("usr_other", At(5, 12), At(5, 15));
            await db.SaveChangesAsync();
        }

        var fading = await app.GetJsonAsync(app.AccountPath("social/fading-friends?" + Between(At(7, 0), At(14, 0))));

        await Assert.That(Set(fading)).IsEquivalentTo(["usr_fade", "usr_gone"]);
        await Assert.That(Ids(fading)[0]).IsEqualTo("usr_gone");
        var gone = Row(fading, "usr_gone");
        await Assert.That(gone.GetProperty("previousTimeMs").GetInt64()).IsEqualTo(Minutes(180));
        await Assert.That(gone.GetProperty("timeMs").GetInt64()).IsEqualTo(0);
        var fade = Row(fading, "usr_fade");
        await Assert.That(fade.GetProperty("previousTimeMs").GetInt64()).IsEqualTo(Minutes(180));
        await Assert.That(fade.GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(90));
        await Assert.That(fade.GetProperty("dropMs").GetInt64()).IsEqualTo(Minutes(90));
        await Assert.That(fading.GetProperty("previousWindow").GetProperty("from").GetDateTimeOffset()).IsEqualTo(At(0, 0));
        await Assert.That(fading.GetProperty("total").GetInt32()).IsEqualTo(2);
    }

    internal static async Task SeedPresenceAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        Friend(db, app.AccountId!, "usr_alice", "Alice", 1);
        Friend(db, app.AccountId!, "usr_bob", "Bob", 2);
        Person(db, "usr_carol", "Carol");
        // Already online when the week begins.
        Online(db, "usr_alice", At(-1, 23), At(0, 1));
        Online(db, "usr_alice", At(0, 20), At(0, 22));
        Online(db, "usr_bob", At(0, 21), At(0, 23));
        // Not a friend: her presence is not the account's to count.
        Online(db, "usr_carol", At(0, 21), At(0, 22));
        await db.SaveChangesAsync();
    }

    // People wanted to know the hours their friends are most often online, to plan playing together.
    [Test, Regressions.Issue(1198)]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Issue_1198_best_time_to_play_counts_distinct_friends_online_per_hour_of_the_callers_week(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedPresenceAsync(app);
        app.Vrchat.ClearRequests();

        var utc = await app.GetJsonAsync(app.AccountPath("social/best-time?" + Between(At(0, 0), At(7, 0))));
        var east = await app.GetJsonAsync(app.AccountPath("social/best-time?" + Between(At(0, 0), At(7, 0), 120)));
        var both = await app.GetJsonAsync(app.AccountPath("social/best-time?userIds=usr_alice,usr_bob&" + Between(At(0, 0), At(7, 0))));

        await Assert.That(utc.GetProperty("rows").GetArrayLength()).IsEqualTo(168);
        await Assert.That(Cell(utc, 1, 0).GetProperty("averageFriends").GetDouble()).IsEqualTo(1);
        await Assert.That(Cell(utc, 1, 20).GetProperty("averageFriends").GetDouble()).IsEqualTo(1);
        await Assert.That(Cell(utc, 1, 21).GetProperty("averageFriends").GetDouble()).IsEqualTo(2);
        await Assert.That(Cell(utc, 1, 21).GetProperty("mostFriends").GetInt32()).IsEqualTo(2);
        await Assert.That(Cell(utc, 1, 22).GetProperty("averageFriends").GetDouble()).IsEqualTo(1);
        await Assert.That(Cell(utc, 1, 23).GetProperty("averageFriends").GetDouble()).IsEqualTo(0);
        await Assert.That(Cell(utc, 2, 21).GetProperty("averageFriends").GetDouble()).IsEqualTo(0);
        await Assert.That(utc.GetProperty("best")[0].GetProperty("hour").GetInt32()).IsEqualTo(21);

        // Two hours east, Bob's last hour is after midnight: Tuesday, hour 0.
        await Assert.That(Cell(east, 1, 23).GetProperty("averageFriends").GetDouble()).IsEqualTo(2);
        await Assert.That(Cell(east, 2, 0).GetProperty("averageFriends").GetDouble()).IsEqualTo(1);
        await Assert.That(Cell(east, 1, 21).GetProperty("averageFriends").GetDouble()).IsEqualTo(0);

        await Assert.That(Cell(both, 1, 21).GetProperty("timesAllOnline").GetInt32()).IsEqualTo(1);
        await Assert.That(Cell(both, 1, 20).GetProperty("timesAllOnline").GetInt32()).IsEqualTo(0);
        await Assert.That(both.GetProperty("best")[0].GetProperty("hour").GetInt32()).IsEqualTo(21);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_friends_pattern_is_their_online_time_by_local_hour_and_weekday(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedPresenceAsync(app);

        var utc = await app.GetJsonAsync(app.AccountPath("social/users/usr_alice/pattern?" + Between(At(0, 0), At(7, 0))));
        var east = await app.GetJsonAsync(app.AccountPath("social/users/usr_alice/pattern?" + Between(At(0, 0), At(7, 0), 180)));

        // The session that began on Sunday evening only counts from the window's start.
        await Assert.That(utc.GetProperty("onlineMs").GetInt64()).IsEqualTo(Minutes(180));
        await Assert.That(utc.GetProperty("sessions").GetInt32()).IsEqualTo(2);
        await Assert.That(Bucket(utc.GetProperty("byHour"), "0")).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(utc.GetProperty("byHour"), "20")).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(utc.GetProperty("byHour"), "21")).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(utc.GetProperty("byWeekday"), "1")).IsEqualTo(Minutes(180));
        await Assert.That(utc.GetProperty("displayName").GetString()).IsEqualTo("Alice");

        // Three hours east the evening runs from 23:00 on Monday to 01:00 on Tuesday.
        await Assert.That(Bucket(east.GetProperty("byHour"), "23")).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(east.GetProperty("byHour"), "0")).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(east.GetProperty("byWeekday"), "2")).IsEqualTo(Minutes(60));
        var cell = east.GetProperty("byHourOfWeek").EnumerateArray().Single(c => c.GetProperty("weekday").GetInt32() == 2);
        await Assert.That(cell.GetProperty("hour").GetInt32()).IsEqualTo(0);
    }

    internal static async Task SeedOwnWeekAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        var hall = World(db, "wrld_hall", "Hall");
        var club = World(db, "wrld_club", "Club");
        // Monday: two instances five minutes apart are one session.
        Stay(db, app.AccountId!, hall, At(0, 12), At(0, 13));
        Stay(db, app.AccountId!, club, At(0, 13, 5), At(0, 14));
        Stay(db, app.AccountId!, hall, At(1, 20), At(1, 21));
        // Wednesday into Thursday.
        Stay(db, app.AccountId!, hall, At(2, 23, 30), At(3, 0, 30));
        // Sunday, after two days off.
        Stay(db, app.AccountId!, club, At(6, 10), At(6, 10, 30));
        await db.SaveChangesAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Own_activity_has_playtime_sessions_top_worlds_buckets_and_streaks(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedOwnWeekAsync(app);
        app.Vrchat.ClearRequests();

        var own = await app.GetJsonAsync(app.AccountPath("social/me?" + Between(At(0, 0), At(7, 0))));

        var totals = own.GetProperty("totals");
        await Assert.That(totals.GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(265));
        await Assert.That(totals.GetProperty("visits").GetInt32()).IsEqualTo(5);
        await Assert.That(totals.GetProperty("sessions").GetInt32()).IsEqualTo(4);
        await Assert.That(totals.GetProperty("instances").GetInt32()).IsEqualTo(2);
        await Assert.That(totals.GetProperty("worlds").GetInt32()).IsEqualTo(2);
        await Assert.That(totals.GetProperty("activeDays").GetInt32()).IsEqualTo(5);

        var streaks = own.GetProperty("streaks");
        await Assert.That(streaks.GetProperty("longestStreak").GetInt32()).IsEqualTo(4);
        await Assert.That(streaks.GetProperty("longestStreakStart").GetString()).IsEqualTo("2026-01-05");
        await Assert.That(streaks.GetProperty("longestStreakEnd").GetString()).IsEqualTo("2026-01-08");
        await Assert.That(streaks.GetProperty("longestBreak").GetInt32()).IsEqualTo(2);
        await Assert.That(streaks.GetProperty("currentStreak").GetInt32()).IsEqualTo(0);
        await Assert.That(streaks.GetProperty("lastActiveDay").GetString()).IsEqualTo("2026-01-11");

        var worlds = own.GetProperty("topWorlds");
        await Assert.That(worlds[0].GetProperty("worldId").GetString()).IsEqualTo("wrld_hall");
        await Assert.That(worlds[0].GetProperty("worldName").GetString()).IsEqualTo("Hall");
        await Assert.That(worlds[0].GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(180));
        await Assert.That(worlds[0].GetProperty("visits").GetInt32()).IsEqualTo(3);
        await Assert.That(worlds[1].GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(85));

        await Assert.That(Bucket(own.GetProperty("byHour"), "12")).IsEqualTo(Minutes(60));
        await Assert.That(Bucket(own.GetProperty("byHour"), "13")).IsEqualTo(Minutes(55));
        await Assert.That(Bucket(own.GetProperty("byHour"), "23")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(own.GetProperty("byHour"), "0")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(own.GetProperty("byWeekday"), "1")).IsEqualTo(Minutes(115));
        await Assert.That(Bucket(own.GetProperty("byWeekday"), "3")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(own.GetProperty("byWeekday"), "4")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(own.GetProperty("byWeekday"), "7")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(own.GetProperty("byMonth"), "2026-01")).IsEqualTo(Minutes(265));
        await Assert.That(Bucket(own.GetProperty("byWeek"), "2026-W02")).IsEqualTo(Minutes(265));
        await Assert.That(Bucket(own.GetProperty("byYear"), "2026")).IsEqualTo(Minutes(265));
        await Assert.That(own.GetProperty("summary").GetString()).Contains("4 h 25 min");
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_utc_offset_moves_playtime_across_midnight_and_changes_the_streaks(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedOwnWeekAsync(app);

        // An hour west, Wednesday's late stay ends before midnight: Thursday is no longer an active day.
        var west = await app.GetJsonAsync(app.AccountPath("social/me?" + Between(At(0, 0), At(7, 0), -60)));
        var streaks = await app.GetJsonAsync(app.AccountPath("social/me/streaks?" + Between(At(0, 0), At(7, 0), -60)));
        var days = await app.GetJsonAsync(app.AccountPath("social/me/timeline?bucket=day&" + Between(At(0, 0), At(7, 0))));
        var weeks = await app.GetJsonAsync(app.AccountPath("social/me/timeline?bucket=week&" + Between(At(0, 0), At(7, 0))));
        var bad = await app.Api.GetAsync(app.AccountPath("social/me/timeline?bucket=fortnight&" + Between(At(0, 0), At(7, 0))));

        await Assert.That(west.GetProperty("totals").GetProperty("activeDays").GetInt32()).IsEqualTo(4);
        await Assert.That(west.GetProperty("streaks").GetProperty("longestStreak").GetInt32()).IsEqualTo(3);
        await Assert.That(west.GetProperty("streaks").GetProperty("longestBreak").GetInt32()).IsEqualTo(3);
        await Assert.That(Bucket(west.GetProperty("byHour"), "22")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(west.GetProperty("byHour"), "23")).IsEqualTo(Minutes(30));
        await Assert.That(Bucket(west.GetProperty("byWeekday"), "4")).IsEqualTo(0);
        await Assert.That(streaks.GetProperty("streaks").GetProperty("longestStreak").GetInt32()).IsEqualTo(3);

        await Assert.That(days.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("key").GetString()!))
            .IsEquivalentTo(["2026-01-05", "2026-01-06", "2026-01-07", "2026-01-08", "2026-01-11"]);
        await Assert.That(Bucket(days.GetProperty("rows"), "2026-01-05")).IsEqualTo(Minutes(115));
        await Assert.That(Bucket(weeks.GetProperty("rows"), "2026-W02")).IsEqualTo(Minutes(265));
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_stay_whose_end_was_never_logged_runs_to_the_next_stay_and_a_day_at_most(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            var hall = World(db, "wrld_hall", "Hall");
            var club = World(db, "wrld_club", "Club");
            // The original stored no duration, which the import brings as a leave equal to the join.
            Stay(db, app.AccountId!, hall, At(0, 12), At(0, 12));
            Stay(db, app.AccountId!, club, At(0, 12, 40), At(0, 13));
            // The game crashed here and was not started again for three days.
            Stay(db, app.AccountId!, hall, At(1, 12), At(1, 12));
            Stay(db, app.AccountId!, club, At(4, 12), At(4, 12, 30));
            await db.SaveChangesAsync();
        }

        var own = await app.GetJsonAsync(app.AccountPath("social/me?" + Between(At(0, 0), At(7, 0))));

        // 40 minutes, 20 minutes, a day, 30 minutes.
        await Assert.That(own.GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(40 + 20 + 24 * 60 + 30));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Invite_counts_are_per_user_and_split_by_direction_and_kind(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        var me = app.AccountId!;
        await using (var db = app.CreateDbContext())
        {
            Friend(db, me, "usr_alice", "Alice", 1);
            Person(db, "usr_bob", "Bob");
            var n = 0;
            void Note(string type, string? sender, string? receiver, DateTimeOffset at) => db.Notifications.Add(new Notification
            {
                Id = $"not_social_{n++}", OwnerUserId = me, Type = type, Version = 1, SenderUserId = sender, ReceiverUserId = receiver, CreatedAt = at, FetchedAt = at,
            });
            Note("invite", "usr_alice", me, At(0, 12));
            Note("invite", "usr_alice", me, At(1, 12));
            Note("requestInvite", "usr_alice", me, At(2, 12));
            Note("invite", me, "usr_alice", At(2, 13));
            Note("invite", "usr_bob", me, At(3, 12));
            // Not an invite, and an invite from before the window.
            Note("friendRequest", "usr_bob", me, At(3, 13));
            Note("invite", "usr_bob", me, At(-3, 12));
            await db.SaveChangesAsync();
        }

        var invites = await app.GetJsonAsync(app.AccountPath("social/invites?" + Between(At(0, 0), At(7, 0))));

        await Assert.That(Set(invites)).IsEquivalentTo(["usr_alice", "usr_bob"]);
        await Assert.That(Ids(invites)[0]).IsEqualTo("usr_alice");
        var alice = Row(invites, "usr_alice");
        await Assert.That(alice.GetProperty("invitesReceived").GetInt32()).IsEqualTo(2);
        await Assert.That(alice.GetProperty("inviteRequestsReceived").GetInt32()).IsEqualTo(1);
        await Assert.That(alice.GetProperty("invitesSent").GetInt32()).IsEqualTo(1);
        await Assert.That(alice.GetProperty("inviteRequestsSent").GetInt32()).IsEqualTo(0);
        await Assert.That(alice.GetProperty("total").GetInt32()).IsEqualTo(4);
        await Assert.That(alice.GetProperty("isFriend").GetBoolean()).IsTrue();
        await Assert.That(alice.GetProperty("displayName").GetString()).IsEqualTo("Alice");
        var bob = Row(invites, "usr_bob");
        await Assert.That(bob.GetProperty("invitesReceived").GetInt32()).IsEqualTo(1);
        await Assert.That(bob.GetProperty("isFriend").GetBoolean()).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Friend_changes_are_counted_per_friend_and_kind_inside_the_window(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            Friend(db, app.AccountId!, "usr_alice", "Alice", 1);
            Friend(db, app.AccountId!, "usr_bob", "Bob", 2);
            Friend(db, app.AccountId!, "usr_still", "Still", 3);
            Person(db, "usr_other", "Other");
            void Status(string userId, DateTimeOffset at) => db.UserStatusChanges.Add(new UserStatusChange { UserId = userId, ChangedAt = at, Status = "busy", PreviousStatus = "active" });
            Status("usr_alice", At(0, 12));
            Status("usr_alice", At(1, 12));
            Status("usr_alice", At(-2, 12));
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = "usr_alice", ChangedAt = At(2, 12) });
            db.UserBioChanges.Add(new UserBioChange { UserId = "usr_bob", ChangedAt = At(1, 12), Bio = "new", PreviousBio = "old" });
            db.UserDisplayNameChanges.Add(new UserDisplayNameChange { UserId = "usr_bob", ChangedAt = At(2, 12), DisplayName = "Bob", PreviousDisplayName = "Robert" });
            for (var i = 0; i < 5; i++) Status("usr_other", At(3, 12 + i));
            await db.SaveChangesAsync();
        }

        var changes = await app.GetJsonAsync(app.AccountPath("social/friend-changes?" + Between(At(0, 0), At(7, 0))));
        var one = await app.GetJsonAsync(app.AccountPath("social/friend-changes?userId=usr_bob&" + Between(At(0, 0), At(7, 0))));

        await Assert.That(Set(changes)).IsEquivalentTo(["usr_alice", "usr_bob"]);
        await Assert.That(Ids(changes)[0]).IsEqualTo("usr_alice");
        var alice = Row(changes, "usr_alice");
        await Assert.That(alice.GetProperty("statusChanges").GetInt32()).IsEqualTo(2);
        await Assert.That(alice.GetProperty("avatarChanges").GetInt32()).IsEqualTo(1);
        await Assert.That(alice.GetProperty("total").GetInt32()).IsEqualTo(3);
        var bob = Row(changes, "usr_bob");
        await Assert.That(bob.GetProperty("bioChanges").GetInt32()).IsEqualTo(1);
        await Assert.That(bob.GetProperty("nameChanges").GetInt32()).IsEqualTo(1);
        await Assert.That(Set(one)).IsEquivalentTo(["usr_bob"]);
    }

    internal static async Task SeedMeetingsAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        var a = World(db, "wrld_a", "World Alpha");
        var b = World(db, "wrld_b", "World Beta");
        var c = World(db, "wrld_c", "World Gamma");
        Person(db, "usr_mika", "Mysterious Mika");
        Friend(db, app.AccountId!, "usr_mike", "Mike");
        Person(db, "usr_zed", "Zed");
        Person(db, "usr_buddy", "Buddy");
        db.UserDisplayNameChanges.Add(new UserDisplayNameChange { UserId = "usr_zed", ChangedAt = At(-9, 0), PreviousDisplayName = "Formerly Zach", DisplayName = "Zed" });
        Stay(db, app.AccountId!, a, At(0, 12), At(0, 13));
        Stay(db, app.AccountId!, b, At(1, 12), At(1, 13));
        Stay(db, app.AccountId!, c, At(2, 12), At(2, 13));
        Stay(db, "usr_mika", a, At(0, 12, 10), At(0, 12, 50));
        Stay(db, "usr_mika", b, At(1, 12), At(1, 12, 30));
        Stay(db, "usr_mika", c, At(2, 12), At(2, 12, 30));
        Stay(db, "usr_mike", a, At(0, 12), At(0, 12, 20));
        // In the same instance as Mika, after Mika had left.
        Stay(db, "usr_zed", b, At(1, 12, 40), At(1, 13));
        Stay(db, "usr_buddy", b, At(1, 12), At(1, 12, 30));
        Stay(db, "usr_buddy", c, At(2, 12), At(2, 12, 30));
        await db.SaveChangesAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Recall_finds_people_by_name_world_window_and_who_else_was_there(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedMeetingsAsync(app);
        app.Vrchat.ClearRequests();

        var byName = await app.GetJsonAsync(app.AccountPath("social/recall?name=mik"));
        var formerName = await app.GetJsonAsync(app.AccountPath("social/recall?name=formerly"));
        var byWorldId = await app.GetJsonAsync(app.AccountPath("social/recall?world=wrld_a"));
        var byWorldName = await app.GetJsonAsync(app.AccountPath("social/recall?world=beta"));
        var withMika = await app.GetJsonAsync(app.AccountPath("social/recall?withUserId=usr_mika"));
        var tuesday = await app.GetJsonAsync(app.AccountPath("social/recall?" + Between(At(1, 0), At(2, 0))));
        var combined = await app.GetJsonAsync(app.AccountPath("social/recall?name=mik&world=alpha&withUserId=usr_mika"));

        // Newest meeting first, friends or not.
        await Assert.That(Set(byName)).IsEquivalentTo(["usr_mika", "usr_mike"]);
        await Assert.That(Ids(byName)[0]).IsEqualTo("usr_mika");
        var mika = Row(byName, "usr_mika");
        await Assert.That(mika.GetProperty("isFriend").GetBoolean()).IsFalse();
        await Assert.That(mika.GetProperty("encounters").GetInt32()).IsEqualTo(3);
        await Assert.That(mika.GetProperty("lastSeen").GetDateTimeOffset()).IsEqualTo(At(2, 12, 30));
        // Three worlds; the two it was last seen in are named.
        await Assert.That(mika.GetProperty("worlds").GetArrayLength()).IsEqualTo(2);
        await Assert.That(mika.GetProperty("worlds")[0].GetProperty("worldName").GetString()).IsEqualTo("World Gamma");
        await Assert.That(mika.GetProperty("worlds")[1].GetProperty("worldName").GetString()).IsEqualTo("World Beta");
        await Assert.That(Row(byName, "usr_mike").GetProperty("isFriend").GetBoolean()).IsTrue();
        await Assert.That(Set(formerName)).IsEquivalentTo(["usr_zed"]);
        await Assert.That(Set(byWorldId)).IsEquivalentTo(["usr_mika", "usr_mike"]);
        await Assert.That(Set(byWorldName)).IsEquivalentTo(["usr_buddy", "usr_mika", "usr_zed"]);
        // Zed came after Mika had left; Mike and Buddy overlapped.
        await Assert.That(Set(withMika)).IsEquivalentTo(["usr_buddy", "usr_mike"]);
        await Assert.That(Set(tuesday)).IsEquivalentTo(["usr_buddy", "usr_mika", "usr_zed"]);
        await Assert.That(Set(combined)).IsEquivalentTo(["usr_mike"]);
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Companions_are_ranked_by_the_days_they_were_seen_with_the_user(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedMeetingsAsync(app);

        var companions = await app.GetJsonAsync(app.AccountPath("social/users/usr_mika/companions"));

        await Assert.That(Set(companions)).IsEquivalentTo(["usr_buddy", "usr_mike"]);
        await Assert.That(Ids(companions)[0]).IsEqualTo("usr_buddy");
        var buddy = Row(companions, "usr_buddy");
        await Assert.That(buddy.GetProperty("sharedDays").GetInt32()).IsEqualTo(2);
        await Assert.That(buddy.GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(60));
        // Mike and Mika were both there for ten minutes.
        await Assert.That(Row(companions, "usr_mike").GetProperty("timeMs").GetInt64()).IsEqualTo(Minutes(10));
        await Assert.That(companions.GetProperty("displayName").GetString()).IsEqualTo("Mysterious Mika");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Friend_circles_come_from_the_stored_links_and_say_when_they_are_sparse(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        var me = app.AccountId!;
        await using (var db = app.CreateDbContext())
        {
            var n = 0;
            foreach (var id in new[] { "a", "b", "c", "d", "e", "f", "g" }) Friend(db, me, "usr_" + id, id.ToUpperInvariant(), ++n);
            Person(db, "usr_outsider", "Outsider");
            void Link(string friend, string mutual) => db.MutualFriendLinks.Add(new MutualFriendLink { OwnerUserId = me, FriendUserId = "usr_" + friend, MutualUserId = "usr_" + mutual, FetchedAt = Day });
            Link("a", "b"); Link("a", "c"); Link("b", "c");
            Link("d", "e"); Link("d", "f"); Link("e", "f");
            // Someone who is not a friend is not in any circle.
            Link("a", "outsider");
            foreach (var id in new[] { "a", "b", "d" })
                db.MutualGraphMetas.Add(new MutualGraphMeta { OwnerUserId = me, FriendUserId = "usr_" + id, LastFetchedAt = Day });
            await db.SaveChangesAsync();
        }
        app.Vrchat.ClearRequests();

        var circles = await app.GetJsonAsync(app.AccountPath("social/circles"));

        var found = circles.GetProperty("circles").EnumerateArray()
            .Select(c => string.Join(",", c.GetProperty("members").EnumerateArray().Select(m => m.GetProperty("displayName").GetString()).Order()))
            .ToList();
        await Assert.That(found).IsEquivalentTo(["A,B,C", "D,E,F"]);
        await Assert.That(circles.GetProperty("circles")[0].GetProperty("density").GetDouble()).IsEqualTo(1);
        await Assert.That(circles.GetProperty("friends").GetInt32()).IsEqualTo(7);
        await Assert.That(circles.GetProperty("friendsFetched").GetInt32()).IsEqualTo(3);
        await Assert.That(circles.GetProperty("unconnected").GetInt32()).IsEqualTo(1);
        await Assert.That(Caveats(circles)).Contains("3 of 7").And.Contains("sparse");
        // The links are read as stored; nothing is fetched.
        await Assert.That(app.Vrchat.Calls).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task The_period_summary_bundles_the_parts_of_a_recap(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        await SeedOwnWeekAsync(app);
        await using (var db = app.CreateDbContext())
        {
            Friend(db, app.AccountId!, "usr_pal", "Pal");
            Person(db, "usr_regular", "Regular");
            Stay(db, "usr_pal", "wrld_hall:1", At(0, 12), At(0, 13));
            Stay(db, "usr_regular", "wrld_hall:1", At(1, 20), At(1, 20, 10));
            Stay(db, "usr_regular", "wrld_club:1", At(6, 10), At(6, 10, 10));
            db.Notifications.Add(new Notification { Id = "not_sum", OwnerUserId = app.AccountId!, Type = "invite", Version = 1, SenderUserId = "usr_pal", CreatedAt = At(1, 0), FetchedAt = At(1, 0) });
            await db.SaveChangesAsync();
        }

        var summary = await app.GetJsonAsync(app.AccountPath("social/summary?" + Between(At(0, 0), At(7, 0))));

        await Assert.That(summary.GetProperty("own").GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsEqualTo(Minutes(265));
        await Assert.That(Ids(summary.GetProperty("mostTimeWith"))[0]).IsEqualTo("usr_pal");
        await Assert.That(Set(summary.GetProperty("nonFriendsOftenSeen"))).IsEquivalentTo(["usr_regular"]);
        await Assert.That(Row(summary.GetProperty("nonFriendsOftenSeen"), "usr_regular").GetProperty("sharedDays").GetInt32()).IsEqualTo(2);
        await Assert.That(summary.GetProperty("fadingFriends").GetProperty("rows").GetArrayLength()).IsEqualTo(0);
        await Assert.That(Row(summary.GetProperty("invites"), "usr_pal").GetProperty("invitesReceived").GetInt32()).IsEqualTo(1);
        await Assert.That(summary.GetProperty("summary").GetString()).Contains("4 h 25 min").And.Contains("Pal");
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task An_account_with_nothing_stored_gets_empty_answers_that_say_nothing_was_observed(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();
        var week = Between(At(0, 0), At(7, 0));

        foreach (var path in new[] { "copresence", "fading-friends", "invites", "friend-changes", "recall", "users/usr_nobody/companions" })
        {
            var result = await app.GetJsonAsync(app.AccountPath($"social/{path}?{week}"));
            await Assert.That(result.GetProperty("rows").GetArrayLength()).IsEqualTo(0).Because(path);
            await Assert.That(result.GetProperty("summary").GetString()).IsNotEmpty().Because(path);
            await Assert.That(result.GetProperty("caveats").GetArrayLength()).IsGreaterThan(0).Because(path);
        }
        var copresence = await app.GetJsonAsync(app.AccountPath("social/copresence?" + week));
        var own = await app.GetJsonAsync(app.AccountPath("social/me?" + week));
        var best = await app.GetJsonAsync(app.AccountPath("social/best-time?" + week));
        var pattern = await app.GetJsonAsync(app.AccountPath("social/users/usr_nobody/pattern?" + week));
        var circles = await app.GetJsonAsync(app.AccountPath("social/circles"));
        var summary = await app.GetJsonAsync(app.AccountPath("social/summary?" + week));

        await Assert.That(Caveats(copresence)).Contains("No game log is stored");
        await Assert.That(own.GetProperty("totals").GetProperty("playtimeMs").GetInt64()).IsEqualTo(0);
        await Assert.That(own.GetProperty("streaks").GetProperty("longestStreak").GetInt32()).IsEqualTo(0);
        await Assert.That(own.GetProperty("topWorlds").GetArrayLength()).IsEqualTo(0);
        await Assert.That(best.GetProperty("rows").GetArrayLength()).IsEqualTo(168);
        await Assert.That(best.GetProperty("best").GetArrayLength()).IsEqualTo(0);
        await Assert.That(pattern.GetProperty("onlineMs").GetInt64()).IsEqualTo(0);
        await Assert.That(circles.GetProperty("circles").GetArrayLength()).IsEqualTo(0);
        await Assert.That(summary.GetProperty("own").GetProperty("totals").GetProperty("visits").GetInt32()).IsEqualTo(0);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_period_is_named_or_given_as_instants_and_a_bad_one_or_an_unknown_account_is_refused(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        await app.LoginAsync();

        var named = await app.GetJsonAsync(app.AccountPath("social/me?window=2026-01&utcOffsetMinutes=60"));
        var rolling = await app.GetJsonAsync(app.AccountPath("social/me?window=7d"));
        var fallback = await app.GetJsonAsync(app.AccountPath("social/me"));
        var bad = await app.Api.GetAsync(app.AccountPath("social/me?window=whenever"));
        var both = await app.Api.GetAsync(app.AccountPath("social/me?window=7d&from=2026-01-01T00:00:00Z"));
        var backwards = await app.Api.GetAsync(app.AccountPath("social/me?from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z"));
        var unknown = await app.Api.GetAsync("/1/accounts/usr_not_here/social/me");

        // January, in a zone an hour east of UTC.
        var window = named.GetProperty("window");
        await Assert.That(window.GetProperty("from").GetDateTimeOffset()).IsEqualTo(new DateTimeOffset(2025, 12, 31, 23, 0, 0, TimeSpan.Zero));
        await Assert.That(window.GetProperty("to").GetDateTimeOffset()).IsEqualTo(new DateTimeOffset(2026, 1, 31, 23, 0, 0, TimeSpan.Zero));
        await Assert.That(window.GetProperty("utcOffsetMinutes").GetInt32()).IsEqualTo(60);
        var week = rolling.GetProperty("window");
        await Assert.That((week.GetProperty("to").GetDateTimeOffset() - week.GetProperty("from").GetDateTimeOffset()).TotalDays).IsEqualTo(7);
        var month = fallback.GetProperty("window");
        await Assert.That((month.GetProperty("to").GetDateTimeOffset() - month.GetProperty("from").GetDateTimeOffset()).TotalDays).IsEqualTo(30);
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(await bad.Content.ReadAsStringAsync()).Contains("Activity.BadTimeWindow");
        await Assert.That(both.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(backwards.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        foreach (var path in new[] { "copresence", "fading-friends", "best-time", "users/usr_x/pattern", "users/usr_x/companions", "me", "me/timeline", "me/streaks", "invites", "friend-changes", "recall", "circles", "summary" })
        {
            var response = await app.Api.GetAsync("/1/accounts/usr_not_here/social/" + path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound).Because(path);
            await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Account.NotFound").Because(path);
        }
    }
}
