using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The charts and Activity tab endpoints answer through Common/Features/Charts and
// Common/Features/UserActivity since they left the accounts controller. The routes, statuses and
// problem types are the contract and did not change with the move; these pin the parts no other
// test asks for.
public sealed class ChartsEndpointTests
{
    [Test]
    public async Task An_unknown_account_answers_account_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        Task<HttpResponseMessage>[] requests =
        [
            app.Api.GetAsync("/1/accounts/usr_nobody/activity/dates"),
            app.Api.GetAsync("/1/accounts/usr_nobody/activity?from=2026-01-01T00:00:00Z&to=2026-01-02T00:00:00Z"),
            app.Api.GetAsync("/1/accounts/usr_nobody/hot-worlds"),
            app.Api.GetAsync("/1/accounts/usr_nobody/hot-worlds/wrld_x/friends"),
            app.Api.GetAsync("/1/accounts/usr_nobody/mutuals"),
            app.Api.PostAsync("/1/accounts/usr_nobody/mutuals/fetch", null),
            app.Api.PostAsync("/1/accounts/usr_nobody/mutuals/usr_x/refresh", null),
        ];
        foreach (var request in requests)
            await Assert.That(await VrcxScenario.ProblemAsync(request)).IsEqualTo((HttpStatusCode.NotFound, "Account.NotFound"));
    }

    [Test]
    public async Task An_account_with_no_history_reads_empty_charts_and_activity()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await Assert.That((await app.GetJsonAsync(app.AccountPath("activity/dates"))).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("hot-worlds"))).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("hot-worlds/wrld_x/friends"))).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("mutuals/fetch"))).GetProperty("running").GetBoolean()).IsFalse();
        await Assert.That((await app.Api.DeleteAsync(app.AccountPath("mutuals/fetch"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        await Assert.That((await app.GetJsonAsync(app.AccountPath("top-worlds"))).GetArrayLength()).IsEqualTo(0);
        var activity = await app.GetJsonAsync(app.AccountPath("users/usr_someone/activity?days=30"));
        await Assert.That(activity.GetProperty("events").GetArrayLength()).IsEqualTo(0);
        await Assert.That(activity.GetProperty("selfVisits").GetArrayLength()).IsEqualTo(0);
    }
    // Upstream 8bccac4e: the mutual graph asks to turn sharing back on and then fetches. The graph
    // reads the account's stored opt-out, which only a friend sync used to write, so the fetch
    // still saw "opted out" right after the user said yes.
    [Test]
    public async Task Turning_mutual_sharing_on_in_the_options_reaches_the_graph_at_once()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: me => me.Set("hasSharedConnectionsOptOut", true));
        await app.LoginAsync();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("mutuals"))).GetProperty("optedOut").GetBoolean()).IsTrue();

        var saved = await app.Api.PutAsJsonAsync(app.AccountPath("me/options"), new { hasSharedConnectionsOptOut = false });

        await Assert.That(saved.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("mutuals"))).GetProperty("optedOut").GetBoolean()).IsFalse();
    }
}
