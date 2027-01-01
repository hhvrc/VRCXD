using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// The user page's Join Count and Time Together: the game log's stays with the user, each once, and
// only those the account's own game log saw (the stays that overlap its own in the same instance).
public sealed class TimeTogetherTests
{
    private static InstanceVisit Own(VrcxScenario app, string location, DateTimeOffset joined, DateTimeOffset? left) =>
        new() { UserId = app.AccountId!, InstanceLocation = location, JoinedAt = joined, LeftAt = left, Source = VisitSource.GameLog };

    [Test]
    public async Task Own_play_time_counts_replayed_game_logs_once_and_includes_uncovered_connection_time()
    {
        await using var app = await VrcxScenario.StartAsync();
        var owner = await app.LoginAsync();
        var path = app.AccountPath($"users/{owner}/together");
        var empty = await app.GetJsonAsync(path);
        await Assert.That(empty.GetProperty("timeTogetherMs").GetInt64()).IsEqualTo(0);

        var t = app.Time.GetUtcNow().AddDays(-1);
        await using var db = app.CreateDbContext();
        db.Worlds.Add(new World { Id = "wrld_t", Name = "T", FirstSeenAt = t, UpdatedAt = t });
        db.Instances.Add(new Instance { Location = "wrld_t:1", WorldId = "wrld_t", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = t });
        db.InstanceVisits.AddRange(
            Own(app, "wrld_t:1", t, t.AddMinutes(30)),
            Own(app, "wrld_t:1", t, t.AddMinutes(31)),
            new InstanceVisit { UserId = owner, InstanceLocation = "wrld_t:1", JoinedAt = t.AddMinutes(1), LeftAt = t.AddMinutes(29), Source = VisitSource.Pipeline },
            new InstanceVisit { UserId = owner, InstanceLocation = "wrld_t:1", JoinedAt = t.AddHours(1), LeftAt = t.AddMinutes(70), Source = VisitSource.Pipeline },
            Own(app, "wrld_t:1", t.AddHours(2), null));
        await db.SaveChangesAsync();
        app.Vrchat.ClearRequests();
        var result = await app.GetJsonAsync(path);
        await Assert.That(result.GetProperty("timeTogetherMs").GetInt64()).IsEqualTo(2_400_000);
        await Assert.That(result.GetProperty("joinCount").GetInt32()).IsEqualTo(3);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Game_log_stays_count_once_and_open_ones_add_no_time()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = "usr_pal", DisplayName = "Pal", FirstSeenAt = t, UpdatedAt = t });
            db.Worlds.Add(new World { Id = "wrld_t", Name = "T", FirstSeenAt = t, UpdatedAt = t });
            db.Instances.Add(new Instance { Location = "wrld_t:1", WorldId = "wrld_t", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = t });
            db.InstanceVisits.AddRange(
                // The account was there each time.
                Own(app, "wrld_t:1", t.AddMinutes(-1), t.AddMinutes(30)),
                Own(app, "wrld_t:1", t.AddHours(2), t.AddHours(3)),
                Own(app, "wrld_t:1", t.AddHours(5), null),
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t, LeftAt = t.AddMinutes(30), Source = VisitSource.GameLog },
                // The same stay stored twice.
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t, LeftAt = t.AddMinutes(30), Source = VisitSource.GameLog },
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t.AddHours(2), LeftAt = t.AddHours(3), Source = VisitSource.GameLog },
                // Still there: counted, no time yet.
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t.AddHours(5), Source = VisitSource.GameLog },
                // Seen by the connection only, not together with the account.
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t.AddHours(4), LeftAt = t.AddHours(4.5), Source = VisitSource.Pipeline });
            await db.SaveChangesAsync();
        }

        var together = await app.GetJsonAsync(app.AccountPath("users/usr_pal/together"));

        await Assert.That(together.GetProperty("joinCount").GetInt32()).IsEqualTo(3);
        await Assert.That(together.GetProperty("timeTogetherMs").GetInt64()).IsEqualTo((long)TimeSpan.FromMinutes(90).TotalMilliseconds);
        // Still there: Last Seen is the stay before, as the original's getUserStats.
        await Assert.That(together.GetProperty("lastSeen").GetDateTimeOffset()).IsEqualTo(t.AddHours(3));
        await Assert.That(together.GetProperty("friendLog").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task Last_seen_is_the_newest_leave_and_the_friend_log_dates_come_newest_first()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = "usr_pal", DisplayName = "Pal", FirstSeenAt = t, UpdatedAt = t });
            db.Worlds.Add(new World { Id = "wrld_t", Name = "T", FirstSeenAt = t, UpdatedAt = t });
            db.Instances.Add(new Instance { Location = "wrld_t:1", WorldId = "wrld_t", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = t });
            db.InstanceVisits.AddRange(
                Own(app, "wrld_t:1", t, t.AddMinutes(30)),
                Own(app, "wrld_t:1", t.AddDays(1), t.AddDays(1).AddHours(1)),
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t, LeftAt = t.AddMinutes(30), Source = VisitSource.GameLog },
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t.AddDays(1), LeftAt = t.AddDays(1).AddHours(1), Source = VisitSource.GameLog });
            db.Friendships.AddRange(
                new Friendship { OwnerUserId = app.AccountId!, FriendUserId = "usr_pal", FriendNumber = 1, StartedAt = t, EndedAt = t.AddDays(2), LastConfirmedAt = t },
                new Friendship { OwnerUserId = app.AccountId!, FriendUserId = "usr_pal", FriendNumber = 1, StartedAt = t.AddDays(3), LastConfirmedAt = t.AddDays(3) });
            await db.SaveChangesAsync();
        }

        var together = await app.GetJsonAsync(app.AccountPath("users/usr_pal/together"));

        await Assert.That(together.GetProperty("lastSeen").GetDateTimeOffset()).IsEqualTo(t.AddDays(1).AddHours(1));
        var log = together.GetProperty("friendLog");
        await Assert.That(log.GetArrayLength()).IsEqualTo(3);
        await Assert.That(log[0].GetProperty("type").GetString()).IsEqualTo("Friend");
        await Assert.That(log[0].GetProperty("createdAt").GetDateTimeOffset()).IsEqualTo(t.AddDays(3));
        await Assert.That(log[1].GetProperty("type").GetString()).IsEqualTo("Unfriend");
        await Assert.That(log[2].GetProperty("type").GetString()).IsEqualTo("Friend");
    }

    // Two accounts on one server, each with its own PC: the stays one PC saw are stored in the same
    // table as the other's, with no owner. They were counted as time together for both accounts.
    [Test]
    public async Task Stays_another_accounts_game_log_saw_are_not_time_together_with_this_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        var pal = app.Vrchat.Friend("usr_pal", "Pal");
        await app.LoginAsync();
        const string other = "usr_tt_other_account";
        const string shared = "wrld_t:1";
        const string theirs = "wrld_t:2";
        var t = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = other, DisplayName = "Other", FirstSeenAt = t, UpdatedAt = t });
            db.Worlds.Add(new World { Id = "wrld_t", Name = "T", FirstSeenAt = t, UpdatedAt = t });
            db.Instances.AddRange(
                new Instance { Location = shared, WorldId = "wrld_t", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = t },
                new Instance { Location = theirs, WorldId = "wrld_t", InstanceId = "2", InstanceName = "2", Type = InstanceAccessType.Public, FirstSeenAt = t });
            db.InstanceVisits.AddRange(
                // This account and Pal, an hour together.
                Own(app, shared, t, t.AddHours(1)),
                new InstanceVisit { UserId = pal.Id, InstanceLocation = shared, JoinedAt = t.AddMinutes(1), LeftAt = t.AddHours(1), Source = VisitSource.GameLog },
                // The other account and Pal: an instance this account never entered, and the shared one a day later.
                new InstanceVisit { UserId = other, InstanceLocation = theirs, JoinedAt = t.AddHours(3), LeftAt = t.AddHours(5), Source = VisitSource.GameLog },
                new InstanceVisit { UserId = pal.Id, InstanceLocation = theirs, JoinedAt = t.AddHours(3), LeftAt = t.AddHours(5), Source = VisitSource.GameLog },
                new InstanceVisit { UserId = other, InstanceLocation = shared, JoinedAt = t.AddDays(1), LeftAt = t.AddDays(1).AddHours(4), Source = VisitSource.GameLog },
                new InstanceVisit { UserId = pal.Id, InstanceLocation = shared, JoinedAt = t.AddDays(1), LeftAt = t.AddDays(1).AddHours(4), Source = VisitSource.GameLog });
            await db.SaveChangesAsync();
        }

        var together = await app.GetJsonAsync(app.AccountPath("users/usr_pal/together"));
        await Assert.That(together.GetProperty("joinCount").GetInt32()).IsEqualTo(1);
        await Assert.That(together.GetProperty("timeTogetherMs").GetInt64()).IsEqualTo((long)TimeSpan.FromMinutes(59).TotalMilliseconds);
        await Assert.That(together.GetProperty("lastSeen").GetDateTimeOffset()).IsEqualTo(t.AddHours(1));

        // The Friend List's Join Count, Time Together and Last Seen are the same numbers.
        var details = await app.GetJsonAsync(app.AccountPath("friends/details"));
        var row = details.GetProperty("friends").EnumerateArray().Single(f => f.GetProperty("userId").GetString() == pal.Id);
        await Assert.That(row.GetProperty("joinCount").GetInt32()).IsEqualTo(1);
        await Assert.That(row.GetProperty("timeTogetherMs").GetInt64()).IsEqualTo((long)TimeSpan.FromMinutes(59).TotalMilliseconds);

        // And the user's Previous Instances lists where this account saw them, not where the other did.
        var previous = await app.GetJsonAsync(app.AccountPath("previous-instances?userId=usr_pal"));
        await Assert.That(previous.EnumerateArray().Select(p => (p.GetProperty("location").GetString()!, p.GetProperty("createdAt").GetDateTimeOffset())))
            .IsEquivalentTo([(shared, t.AddMinutes(1))]);
        var players = await app.GetJsonAsync(app.AccountPath($"previous-instances/players?location={Uri.EscapeDataString(shared)}"));
        await Assert.That(players.GetProperty("stays").EnumerateArray().Select(s => s.GetProperty("userId").GetString()!)).IsEquivalentTo([app.AccountId!, pal.Id]);
    }

    // The original stores no duration for a stay the game crashed out of, and the import brings it as
    // a leave equal to the join: who was there is still that account's, up to its next stay.
    [Test]
    public async Task A_stay_of_the_account_that_was_never_closed_runs_until_its_next_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var t = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = "usr_pal", DisplayName = "Pal", FirstSeenAt = t, UpdatedAt = t });
            db.Worlds.Add(new World { Id = "wrld_t", Name = "T", FirstSeenAt = t, UpdatedAt = t });
            db.Instances.AddRange(
                new Instance { Location = "wrld_t:1", WorldId = "wrld_t", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = t },
                new Instance { Location = "wrld_t:2", WorldId = "wrld_t", InstanceId = "2", InstanceName = "2", Type = InstanceAccessType.Public, FirstSeenAt = t });
            db.InstanceVisits.AddRange(
                Own(app, "wrld_t:1", t, t),
                Own(app, "wrld_t:2", t.AddHours(2), t.AddHours(3)),
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t.AddMinutes(10), LeftAt = t.AddMinutes(40), Source = VisitSource.GameLog },
                // After the account had moved on: someone else's PC saw this.
                new InstanceVisit { UserId = "usr_pal", InstanceLocation = "wrld_t:1", JoinedAt = t.AddHours(4), LeftAt = t.AddHours(6), Source = VisitSource.GameLog });
            await db.SaveChangesAsync();
        }

        var together = await app.GetJsonAsync(app.AccountPath("users/usr_pal/together"));

        await Assert.That(together.GetProperty("joinCount").GetInt32()).IsEqualTo(1);
        await Assert.That(together.GetProperty("timeTogetherMs").GetInt64()).IsEqualTo((long)TimeSpan.FromMinutes(30).TotalMilliseconds);
    }

    // The user page counted joins with someone, and the list behind that number was empty. The
    // count and the list come from the same stays.
    [Test, Regressions.Issue(1633)]
    public async Task Issue_1633_every_counted_join_is_in_the_previous_instances_list()
    {
        await using var app = await VrcxScenario.StartAsync();
        var pal = app.Vrchat.Friend("usr_counted", "Pal");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-count");
        var t = app.Time.GetUtcNow().AddHours(-5);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated(app.AccountId!, "Me").At(t),
            GameLog.Location("wrld_count:1~region(eu)", "One").At(t),
            GameLog.PlayerJoined("Pal", pal.Id).At(t.AddMinutes(1)),
            GameLog.PlayerLeft("Pal", pal.Id).At(t.AddMinutes(20)),
            // A line with the name alone, as old logs have it, and a stay the log never closed.
            GameLog.Location("wrld_count:2~region(eu)", "Two").At(t.AddHours(1)),
            GameLog.PlayerJoined("Pal", null).At(t.AddHours(1).AddMinutes(1)),
            GameLog.Location("wrld_count:3~region(eu)", "Three").At(t.AddHours(2)),
            GameLog.PlayerJoined("Pal", pal.Id).At(t.AddHours(2).AddMinutes(1)));

        var joins = (await app.GetJsonAsync(app.AccountPath($"users/{pal.Id}/together"))).GetProperty("joinCount").GetInt32();
        var previous = (await app.GetJsonAsync(app.AccountPath($"previous-instances?userId={pal.Id}"))).EnumerateArray()
            .Select(p => p.GetProperty("location").GetString()).ToList();

        await Assert.That(joins).IsGreaterThanOrEqualTo(2);
        await Assert.That(previous.Count).IsEqualTo(joins);
        await Assert.That(previous).Contains("wrld_count:1~region(eu)");
        await Assert.That(previous).Contains("wrld_count:3~region(eu)");
    }
}
