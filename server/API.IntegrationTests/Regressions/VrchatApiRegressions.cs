using System.Text.RegularExpressions;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Regressions;

[Category("Regression")]
public sealed class VrchatApiRegressions
{
    // VRChat asked API users to name themselves as "application/version contact" and to stop sending
    // Origin and Referer, which it began to filter on. Every call the server makes does both.
    [Test, Issue(492), Issue(587)]
    public async Task Issue_492_every_call_to_vrchat_names_the_application_and_sends_no_origin_or_referer()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_alice", "Alice");
        await app.LoginAsync();
        await app.Jobs.FriendSyncAsync();

        var requests = app.Vrchat.Requests;
        await Assert.That(requests.Count).IsGreaterThan(0);
        foreach (var request in requests)
        {
            var headers = request.Headers ?? throw new InvalidOperationException("The fake did not record headers.");
            await Assert.That(headers.TryGetValue("User-Agent", out var agent) && Regex.IsMatch(agent, @"^[^\s/]+/[^\s]+ \S+")).IsTrue().Because(request.Call);
            await Assert.That(headers.ContainsKey("Origin")).IsFalse().Because(request.Call);
            await Assert.That(headers.ContainsKey("Referer")).IsFalse().Because(request.Call);
        }
    }

    // VRChat announced it would stop sending a user's username. Users are keyed by id, so an account
    // and friends without one log in, sync and keep following the pipeline.
    [Test, Issue(429)]
    public async Task Issue_429_users_without_a_username_still_sync_and_follow_updates()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: me => me.Without("username"));
        var alice = app.Vrchat.Friend("usr_alice", "Alice", u => u.Without("username"));
        await app.LoginAsync();

        alice.Name("Alicia");
        await app.Pipeline.FriendUpdateAsync(alice);
        await app.Jobs.FriendSyncAsync();

        var friends = await app.GetJsonAsync(app.AccountPath("friends"));
        var stored = friends.EnumerateArray().Single();
        await Assert.That(stored.GetProperty("userId").GetString()).IsEqualTo("usr_alice");
        await Assert.That(stored.GetProperty("displayName").GetString()).IsEqualTo("Alicia");
    }
}
