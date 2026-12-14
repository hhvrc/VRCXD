using System.Net;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The friends endpoints answer through Common/Features/Friends (FriendQueries and FriendActions)
// since they left the accounts controller. These pin the problems they map: the routes, statuses
// and problem types are the contract and did not change with the move.
public sealed class FriendsEndpointTests
{
    [Test]
    public async Task Reads_of_an_unknown_account_answer_account_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        foreach (var path in new[] { "friends", "friends/details", "friend-log" })
            await Assert.That(await VrcxScenario.ProblemAsync(app.Api.GetAsync($"/1/accounts/usr_nobody/{path}"))).IsEqualTo((HttpStatusCode.NotFound, "Account.NotFound"));
        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.DeleteAsync("/1/accounts/usr_nobody/friend-log/Friend:1"))).IsEqualTo((HttpStatusCode.NotFound, "Account.NotFound"));
    }

    [Test]
    public async Task Actions_without_a_live_session_answer_no_live_session_and_do_not_call_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        Task<HttpResponseMessage>[] actions =
        [
            app.Api.PostAsync("/1/accounts/usr_nobody/friend-requests/usr_x", null),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/friend-requests/usr_x"),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/friends/usr_x"),
            app.Api.PostAsync("/1/accounts/usr_nobody/friends/usr_x/load", null),
            app.Api.PostAsync("/1/accounts/usr_nobody/friends/refresh", null),
        ];
        foreach (var action in actions)
            await Assert.That(await VrcxScenario.ProblemAsync(action)).IsEqualTo((HttpStatusCode.Conflict, "Account.NoLiveSession"));
        app.Vrchat.AssertNotCalled("POST", "user/usr_x/friendRequest");
        app.Vrchat.AssertNotCalled("DELETE", "user/usr_x/friendRequest");
        app.Vrchat.AssertNotCalled("DELETE", "auth/user/friends/usr_x");
        app.Vrchat.AssertNotCalled("GET", "users/usr_x");
    }

    [Test]
    public async Task A_refusal_from_vrchat_answers_an_upstream_problem_and_logs_no_friend_request()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Fail("POST", "user/usr_x/friendRequest", HttpStatusCode.BadRequest, "nope");

        await Assert.That(await VrcxScenario.ProblemAsync(app.Api.PostAsync(app.AccountPath("friend-requests/usr_x"), null))).IsEqualTo((HttpStatusCode.BadGateway, "Vrchat.Upstream"));

        await Assert.That((await app.GetJsonAsync(app.AccountPath("friend-log"))).GetArrayLength()).IsEqualTo(0);
    }

    // The Friend List stopped at 500 friends, and those past it could not be reached on any page.
    [Test, Regressions.Issue(1658)]
    public async Task Issue_1658_the_friend_details_hold_every_friend_past_five_hundred()
    {
        await using var app = await VrcxScenario.StartAsync();
        var all = Enumerable.Range(0, 620).Select(i => $"usr_many{i:D4}").ToArray();
        foreach (var (id, i) in all.Select((id, i) => (id, i)))
            app.Vrchat.Friend(id, $"Friend {i}", i % 2 == 0 ? u => u.OnlineAt("private") : null);
        await app.LoginAsync();

        var friends = (await app.GetJsonAsync(app.AccountPath("friends/details"))).GetProperty("friends");

        await Assert.That(friends.EnumerateArray().Select(f => f.GetProperty("userId").GetString()!)).IsEquivalentTo(all);
    }
}
