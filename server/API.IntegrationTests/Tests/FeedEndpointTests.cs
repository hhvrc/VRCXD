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
    public async Task A_text_search_finds_bio_rows()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_feed_bio_search", "Alice", u => u.Bio("old bio"));
        await app.LoginAsync();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "first load");
        alice.Bio("new bio", "https://example.com/Linked");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "second load");

        async Task<bool> FindsAsync(string search) =>
            (await app.GetJsonAsync(app.AccountPath($"feed?search={Uri.EscapeDataString(search)}&types=Bio")))
                .EnumerateArray().Any(r => r.GetProperty("userId").GetString() == alice.Id);

        // As the original's searchFeedDatabase, a bio row matches on the name, the new bio and the
        // links, in any case, but not on the previous bio.
        await Assert.That(await FindsAsync("Alice")).IsTrue();
        await Assert.That(await FindsAsync("NEW BIO")).IsTrue();
        await Assert.That(await FindsAsync("linked")).IsTrue();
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
}
