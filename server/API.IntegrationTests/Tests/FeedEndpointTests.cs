using VRCX.Common.VrcxDb;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.Features.Feed;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The feed endpoints answer through Common/Features/Feed since they left the accounts controller.
// The routes, statuses and problem types are the contract and did not change with the move; these
// pin the parts no other test asks for.
public sealed class FeedEndpointTests
{
    [Test, Regressions.Issue(233)]
    public async Task Issue_233_going_to_ask_me_keeps_the_move_from_a_world_to_private()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friend = app.Vrchat.Friend("usr_away", "Friend");
        await app.LoginAsync();
        const string world = "wrld_club:1~region(eu)";
        await app.Pipeline.FriendOnlineAsync(friend, world);
        await app.Pipeline.FriendUpdateAsync(friend.Status("ask me"));
        await app.Pipeline.FriendLocationAsync(friend, "private");

        var feed = await app.GetJsonAsync(app.AccountPath("feed?types=GPS,Status"));
        var move = feed.EnumerateArray().Single(r => r.GetProperty("type").GetString() == "GPS");
        await Assert.That(move.GetProperty("previousLocation").GetString()).IsEqualTo(world);
        await Assert.That(move.GetProperty("location").GetString()).IsEqualTo("private");
        await Assert.That(feed.EnumerateArray().Any(r => r.GetProperty("type").GetString() == "Status")).IsTrue();
    }

    [Test]
    public async Task A_stored_destination_update_is_not_a_move()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friend = app.Vrchat.Friend("usr_place", "Friend");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.PresenceEvents.Add(new PresenceEvent { UserId = friend.Id, At = app.Time.GetUtcNow(), Kind = PresenceKind.Location,
                PreviousState = UserState.Online, PreviousLocation = "private", Location = "private" });
            foreach (var tag in new[] { "offline:offline", "traveling:traveling" })
            {
                db.PresenceEvents.Add(new PresenceEvent { UserId = friend.Id, At = app.Time.GetUtcNow(), Kind = PresenceKind.Location,
                    PreviousState = UserState.Online, PreviousLocation = "private", Location = tag });
                db.PresenceEvents.Add(new PresenceEvent { UserId = friend.Id, At = app.Time.GetUtcNow(), Kind = PresenceKind.Location,
                    PreviousState = UserState.Online, PreviousLocation = tag, Location = "private" });
            }
            await db.SaveChangesAsync();
        }
        await Assert.That((await app.GetJsonAsync(app.AccountPath("feed?types=GPS"))).GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task An_unknown_account_answers_account_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        Task<HttpResponseMessage>[] requests =
        [
            app.Api.GetAsync("/1/accounts/usr_nobody/feed"),
            app.Api.PostAsJsonAsync("/1/accounts/usr_nobody/database/purge-avatar-feed", new { all = true }),
        ];
        foreach (var request in requests)
        {
            var response = await request;
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("Account.NotFound");
        }
    }

    [Test]
    public async Task The_type_filter_narrows_the_feed_and_ignores_names_that_are_not_types()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_alice", "Alice", u => u.Bio("old bio"));
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "first load");
        alice.Bio("new bio");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "second load");

        bool HasBio(JsonElement rows) => rows.EnumerateArray().Any(r => r.GetProperty("type").GetString() == "Bio" && r.GetProperty("userId").GetString() == alice.Id);
        await Assert.That(HasBio(await app.GetJsonAsync(app.AccountPath("feed")))).IsTrue();
        var bio = await app.GetJsonAsync(app.AccountPath("feed?types=Bio,NotAType"));
        await Assert.That(bio.EnumerateArray().Select(r => r.GetProperty("type").GetString()!).Distinct().ToArray()).IsEquivalentTo(new[] { "Bio" });
        await Assert.That(HasBio(await app.GetJsonAsync(app.AccountPath("feed?types=Status")))).IsFalse();
    }

    // The original's userEventCoordinator ignores a return to the previous location and
    // restores $location_at with the travel time taken out of the stay.
    [Test]
    public async Task Returning_to_private_after_traveling_does_not_add_a_GPS_move()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_travel", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, "private");
        await app.Pipeline.FriendLocationAsync(alice, "traveling");
        await app.Pipeline.FriendLocationAsync(alice, "private");

        var feed = await app.GetJsonAsync(app.AccountPath("feed?types=GPS"));
        await Assert.That(feed.EnumerateArray().Any(r => r.GetProperty("userId").GetString() == alice.Id)).IsFalse();
    }

    [Test]
    public async Task Returning_to_private_after_traveling_excludes_the_trip_from_the_stay()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_travel", "Alice");
        await app.LoginAsync();
        // The scenario clock advances with wall time and orders rapid reads a millisecond apart.
        // Bound each stay by its actual frames, excluding both minutes on the way.
        var beforeOnline = app.Time.GetUtcNow();
        await app.Pipeline.FriendOnlineAsync(alice, "private");
        var afterOnline = app.Time.GetUtcNow();
        app.Time.Advance(TimeSpan.FromMinutes(5));
        var beforeTravel = app.Time.GetUtcNow();
        await app.Pipeline.FriendLocationAsync(alice, "traveling");
        var afterTravel = app.Time.GetUtcNow();
        app.Time.Advance(TimeSpan.FromMinutes(2));
        var beforeReturn = app.Time.GetUtcNow();
        await app.Pipeline.FriendLocationAsync(alice, "private");
        var afterReturn = app.Time.GetUtcNow();
        app.Time.Advance(TimeSpan.FromMinutes(3));
        const string club = "wrld_feed_club:1~region(eu)";
        await app.Pipeline.FriendLocationAsync(alice, club);

        var feed = await app.GetJsonAsync(app.AccountPath("feed?types=GPS"));
        var move = feed.EnumerateArray().Single(r => r.GetProperty("location").GetString() == club);
        var left = move.GetProperty("createdAt").GetDateTimeOffset();
        var shortest = beforeTravel - afterOnline + (left - afterReturn);
        var longest = afterTravel - beforeOnline + (left - beforeReturn);
        await Assert.That(move.GetProperty("time").GetInt64()).IsBetween((long)shortest.TotalMilliseconds, (long)longest.TotalMilliseconds);
    }

    [Test]
    public async Task A_move_names_the_world_the_friend_came_from()
    {
        await using var app = await VrcxScenario.StartAsync();
        var club = app.Vrchat.World("wrld_feed_club", "Club");
        var lounge = app.Vrchat.World("wrld_feed_lounge", "Lounge");
        var alice = app.Vrchat.Friend("usr_feed_mover", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, "wrld_feed_club:1~region(eu)", club);
        await app.Pipeline.FriendLocationAsync(alice, "wrld_feed_lounge:2~region(eu)", lounge);

        var feed = await app.GetJsonAsync(app.AccountPath("feed?types=GPS"));

        var move = feed.EnumerateArray().Single(r => r.GetProperty("userId").GetString() == alice.Id);
        await Assert.That(move.GetProperty("worldName").GetString()).IsEqualTo("Lounge");
        await Assert.That(move.GetProperty("previousLocation").GetString()).IsEqualTo("wrld_feed_club:1~region(eu)");
        await Assert.That(move.GetProperty("previousWorldName").GetString()).IsEqualTo("Club");
    }

    [Test]
    public async Task Excluded_users_are_left_out_of_every_source_and_of_a_location_search()
    {
        // Upstream b948a39d: the Feed's exclude filter, applied to every feed table as its buildUserIdQuery is.
        await using var app = await VrcxScenario.StartAsync();
        var club = app.Vrchat.World("wrld_feed_club", "Club");
        var lounge = app.Vrchat.World("wrld_feed_lounge", "Lounge");
        var alice = app.Vrchat.Friend("usr_feed_hidden", "Alice", u => u.Bio("old bio"));
        var bob = app.Vrchat.Friend("usr_feed_shown", "Bob", u => u.Bio("old bio"));
        await app.LoginAsync();
        foreach (var friend in new[] { alice, bob })
        {
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{friend.Id}/load"), null), "first load");
            friend.Bio("new bio");
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{friend.Id}/load"), null), "second load");
            await app.Pipeline.FriendOnlineAsync(friend, "wrld_feed_club:1~region(eu)", club);
            await app.Pipeline.FriendLocationAsync(friend, "wrld_feed_lounge:2~region(eu)", lounge);
        }

        string[] Users(JsonElement rows) => rows.EnumerateArray().Select(r => r.GetProperty("userId").GetString()!).Distinct().Order().ToArray();
        string[] Types(JsonElement rows, string userId) => rows.EnumerateArray().Where(r => r.GetProperty("userId").GetString() == userId).Select(r => r.GetProperty("type").GetString()!).Distinct().Order().ToArray();

        var all = await app.GetJsonAsync(app.AccountPath("feed"));
        await Assert.That(Types(all, alice.Id)).IsEquivalentTo(new[] { "Bio", "GPS", "Online" });
        await Assert.That(Users(all)).IsEquivalentTo(new[] { bob.Id, alice.Id }.Order().ToArray());

        var hidden = await app.GetJsonAsync(app.AccountPath($"feed?exclude={alice.Id},usr_feed_nobody"));
        await Assert.That(Users(hidden)).IsEquivalentTo(new[] { bob.Id });
        await Assert.That(Types(hidden, bob.Id)).IsEquivalentTo(new[] { "Bio", "GPS", "Online" });
        // A search by place reads the presence rows another way; the excluded stay out of it too.
        await Assert.That(Users(await app.GetJsonAsync(app.AccountPath($"feed?search=wrld_feed_lounge&exclude={alice.Id}")))).IsEquivalentTo(new[] { bob.Id });
        // A name search too (all but Bio, whose text search is broken: see the skipped test below).
        await Assert.That(Users(await app.GetJsonAsync(app.AccountPath($"feed?search=Alice&types=GPS,Online,Offline,Status,Avatar")))).IsEquivalentTo(new[] { alice.Id });
        await Assert.That(Users(await app.GetJsonAsync(app.AccountPath($"feed?search=Alice&types=GPS,Online,Offline,Status,Avatar&exclude={alice.Id}")))).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_text_search_finds_bio_rows(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        var alice = app.Vrchat.Friend("usr_feed_bio_search", "Alice", u => u.Bio("old bio"));
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "first load");
        alice.Bio("new bio", "https://example.com/Linked", "https://example.com/?a=1&b=\u00e9t\u00e9");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "second load");

        async Task<bool> FindsAsync(string search) =>
            (await app.GetJsonAsync(app.AccountPath($"feed?search={Uri.EscapeDataString(search)}&types=Bio")))
                .EnumerateArray().Any(r => r.GetProperty("userId").GetString() == alice.Id);

        // As the original's searchFeedDatabase, a bio row matches on the name, the new bio and the
        // links, in any case, but not on the previous bio.
        await Assert.That(await FindsAsync("Alice")).IsTrue();
        await Assert.That(await FindsAsync("NEW BIO")).IsTrue();
        await Assert.That(await FindsAsync("linked")).IsTrue();
        await Assert.That(await FindsAsync("a=1&b=\u00e9t\u00e9")).IsTrue();
        await Assert.That(await FindsAsync("old bio")).IsFalse();
        await Assert.That(await FindsAsync("nothing like it")).IsFalse();
    }

    [Test]
    public async Task Excluded_user_ids_are_parsed_once_each_and_bounded()
    {
        await Assert.That(FeedService.ParseUserIds(null)).IsEmpty();
        await Assert.That(FeedService.ParseUserIds(" usr_a, usr_b,,usr_a,wrld_x,nope")).IsEquivalentTo(new[] { "usr_a", "usr_b" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var many = string.Join(',', Enumerable.Range(0, FeedService.MaxExcludedUsers + 20).Select(i => $"usr_{i}"));
        await Assert.That(FeedService.ParseUserIds(many).Length).IsEqualTo(FeedService.MaxExcludedUsers);
    }

    [Test]
    public async Task Feed_types_are_parsed_as_the_endpoint_takes_them()
    {
        await Assert.That(FeedService.ParseTypes(null)).IsEmpty();
        // Any case, by the type's own name, once; what is not a type is dropped.
        await Assert.That(FeedService.ParseTypes("GPS, online,,nope,gps")).IsEquivalentTo(new[] { "GPS", "Online" });
    }

    // Typing "public" or "private" in the Avatar feed's search only matched avatars with the word in
    // their name. As in the original, the words also pick other people's avatars and the friend's own.
    [Test, Regressions.Issue(1648)]
    public async Task Issue_1648_searching_the_avatar_feed_for_public_or_private_filters_by_who_made_the_avatar()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_wearer", "Alice");
        await app.LoginAsync();
        var t0 = app.Time.GetUtcNow().AddHours(-1);
        await using (var db = app.CreateDbContext())
        {
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = t0, AvatarName = "Homemade", AvatarOwnerId = alice.Id });
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = t0.AddMinutes(1), AvatarName = "Store Fox", AvatarOwnerId = "usr_feed_maker" });
            await db.SaveChangesAsync();
        }

        async Task<string[]> FindAsync(string search) =>
            [.. (await app.GetJsonAsync(app.AccountPath($"feed?types=Avatar&search={search}"))).EnumerateArray().Select(r => r.GetProperty("avatarName").GetString()!)];

        await Assert.That(await FindAsync("public")).IsEquivalentTo(new[] { "Store Fox" });
        await Assert.That(await FindAsync("private")).IsEquivalentTo(new[] { "Homemade" });
        await Assert.That(await FindAsync("fox")).IsEquivalentTo(new[] { "Store Fox" });
    }

    [Test]
    public async Task Avatar_search_uses_the_recovered_name_and_owner_before_the_page_limit()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_wearer", "Alice");
        await app.LoginAsync();
        var at = app.Time.GetUtcNow().AddHours(-1);
        const string image = "https://img.test/fox.png";
        const string thumb = "https://img.test/cat.png";
        await using (var db = app.CreateDbContext())
        {
            db.Avatars.Add(new Avatar { Id = "avtr_fox", Name = "Forest Fox", AuthorId = alice.Id, ImageUrl = image, FirstSeenAt = at });
            db.Avatars.Add(new Avatar { Id = "avtr_cat", Name = "Cat", AuthorId = app.AccountId, ThumbnailImageUrl = thumb, FirstSeenAt = at });
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = at, ImageUrl = image, ThumbnailImageUrl = thumb });
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = at.AddMinutes(1), ImageUrl = image, AvatarName = "Historical" });
            db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = at.AddMinutes(2), ThumbnailImageUrl = thumb });
            await db.SaveChangesAsync();
        }

        async Task<string[]> FindAsync(string search, int limit = 50) =>
            [.. (await app.GetJsonAsync(app.AccountPath($"feed?types=Avatar&search={search}&limit={limit}"))).EnumerateArray().Select(r => r.GetProperty("avatarName").GetString()!)];

        await Assert.That(await FindAsync("FOX", limit: 1)).IsEquivalentTo(new[] { "Forest Fox" });
        await Assert.That(await FindAsync("private")).IsEquivalentTo(new[] { "Historical", "Forest Fox" });
        await Assert.That(await FindAsync("public")).IsEquivalentTo(new[] { "Cat" });
        await Assert.That(await FindAsync("fox")).IsEquivalentTo(new[] { "Forest Fox" });
    }

    // After the PC woke from sleep the Feed showed a friend's entries twice, at twice the table size.
    // What VRChat says again after a reconnect adds no row, and a page is never over its size.
    [Test, Regressions.Issue(1631)]
    public async Task Issue_1631_hearing_the_same_again_after_a_reconnect_does_not_double_feed_rows()
    {
        await using var app = await VrcxScenario.StartAsync();
        var club = app.Vrchat.World("wrld_feed_club", "Club");
        var lounge = app.Vrchat.World("wrld_feed_lounge", "Lounge");
        var alice = app.Vrchat.Friend("usr_feed_woken", "Alice");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(alice, "wrld_feed_club:1~region(eu)", club);
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await app.Pipeline.FriendLocationAsync(alice, "wrld_feed_lounge:2~region(eu)", lounge);
        alice.Status("busy", "working");
        await app.Pipeline.FriendUpdateAsync(alice);

        async Task<(string Type, long RowId)[]> RowsAsync(string query = "") =>
            [.. (await app.GetJsonAsync(app.AccountPath("feed" + query))).EnumerateArray().Select(r => (r.GetProperty("type").GetString()!, r.GetProperty("rowId").GetInt64()))];
        var before = await RowsAsync();
        await Assert.That(before.Select(r => r.Type)).IsEquivalentTo(new[] { "Status", "GPS", "Online" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.ReconnectedAsync();
        await app.Pipeline.FriendOnlineAsync(alice, "wrld_feed_lounge:2~region(eu)", lounge);
        await app.Pipeline.FriendLocationAsync(alice, "wrld_feed_lounge:2~region(eu)", lounge);
        await app.Pipeline.FriendUpdateAsync(alice);
        await app.Jobs.FriendSyncAsync();

        await Assert.That(await RowsAsync()).IsEquivalentTo(before, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(await RowsAsync("?limit=2")).IsEquivalentTo(before.Take(2).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // With 50 rows or more a page, the feed showed rows of random dates and the same rows twice: rows
    // of different kinds shared an id. A row is named by its kind and id, newest first.
    [Test, Regressions.Issue(1801)]
    public async Task Issue_1801_a_long_feed_of_every_kind_names_each_row_once_and_stays_in_order()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_long", "Alice");
        await app.LoginAsync();
        var t0 = app.Time.GetUtcNow().AddDays(-1);
        t0 = new DateTimeOffset(t0.Ticks - t0.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        await using (var db = app.CreateDbContext())
        {
            for (var i = 0; i < 40; i++)
            {
                var at = t0.AddMinutes(i);
                db.PresenceEvents.Add(new PresenceEvent { UserId = alice.Id, At = at, Kind = PresenceKind.Online, Location = "private", PreviousState = UserState.Offline });
                db.UserStatusChanges.Add(new UserStatusChange { UserId = alice.Id, ChangedAt = at, Status = "busy", PreviousStatus = "active" });
                db.UserBioChanges.Add(new UserBioChange { UserId = alice.Id, ChangedAt = at, Bio = $"bio {i}", PreviousBio = "old" });
                db.UserAvatarChanges.Add(new UserAvatarChange { UserId = alice.Id, ChangedAt = at, AvatarName = $"avatar {i}" });
            }
            await db.SaveChangesAsync();
        }

        async Task<List<(string Type, long RowId, DateTimeOffset At)>> RowsAsync(int limit) =>
            [.. (await app.GetJsonAsync(app.AccountPath($"feed?limit={limit}"))).EnumerateArray()
                .Select(r => (r.GetProperty("type").GetString()!, r.GetProperty("rowId").GetInt64(), r.GetProperty("createdAt").GetDateTimeOffset()))];
        var hundred = await RowsAsync(100);

        await Assert.That(hundred.Count).IsEqualTo(100);
        await Assert.That(hundred.Select(r => (r.Type, r.RowId)).Distinct().Count()).IsEqualTo(100);
        await Assert.That(hundred.Select(r => r.At)).IsInDescendingOrder();
        await Assert.That(await RowsAsync(50)).IsEquivalentTo(hundred.Take(50).ToList(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // A friend who kept hopping between worlds filled the feed until nobody else's rows could be
    // seen. Leaving them out of the feed gives their places to the others.
    [Test, Regressions.Issue(1575)]
    public async Task Issue_1575_an_excluded_friends_rows_take_no_room_in_the_feed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var quiet = app.Vrchat.Friend("usr_feed_quiet", "Quiet");
        var hopper = app.Vrchat.Friend("usr_feed_hopper", "Hopper");
        await app.LoginAsync();
        await app.Pipeline.FriendOnlineAsync(quiet, "private");
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await app.Pipeline.FriendOnlineAsync(hopper, "wrld_hop:1~region(eu)");
        for (var i = 2; i <= 6; i++) await app.Pipeline.FriendLocationAsync(hopper, $"wrld_hop:{i}~region(eu)");

        async Task<string[]> WhoAsync(string query) =>
            [.. (await app.GetJsonAsync(app.AccountPath("feed?limit=3" + query))).EnumerateArray().Select(r => r.GetProperty("userId").GetString()!).Distinct()];

        await Assert.That(await WhoAsync("")).IsEquivalentTo(new[] { hopper.Id });
        await Assert.That(await WhoAsync($"&exclude={hopper.Id}")).IsEquivalentTo(new[] { quiet.Id });
    }
}
