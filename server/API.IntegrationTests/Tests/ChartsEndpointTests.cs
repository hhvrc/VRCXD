using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The charts and Activity tab endpoints answer through Common/Features/Charts and
// Common/Features/UserActivity since they left the accounts controller. The routes, statuses and
// problem types are the contract and did not change with the move; these pin the parts no other
// test asks for.
public sealed class ChartsEndpointTests
{
    [Test, Regressions.Issue(1189)]
    public async Task Issue_1189_activity_bars_stop_at_the_selected_day_even_for_stays_spanning_both_boundaries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var guest = app.Vrchat.Friend("usr_chart_guest", "Guest");
        await app.LoginAsync();
        var day = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);
        const string location = "wrld_chart:1";
        await using (var db = app.CreateDbContext())
        {
            db.Worlds.Add(new World { Id = "wrld_chart", Name = "Club", FirstSeenAt = day });
            db.Instances.Add(new Instance { Location = location, WorldId = "wrld_chart", InstanceId = "1", InstanceName = "1", Type = InstanceAccessType.Public, FirstSeenAt = day });
            void Stay(string id, int start, int end) => db.InstanceVisits.Add(new InstanceVisit
            {
                UserId = id, InstanceLocation = location, JoinedAt = day.AddHours(start),
                LeftAt = day.AddHours(end), Source = VisitSource.GameLog
            });
            Stay(app.AccountId!, -2, 1);
            Stay(app.AccountId!, 22, 28);
            Stay(guest.Id, -3, 30);
            await db.SaveChangesAsync();
        }

        var activity = await app.GetJsonAsync(app.AccountPath("activity?from=2026-01-02T00:00:00Z&to=2026-01-03T00:00:00Z"));
        var own = activity.GetProperty("currentUserData");
        await Assert.That(own.GetArrayLength()).IsEqualTo(2);
        await Assert.That(own[0].GetProperty("joinedAt").GetDateTimeOffset()).IsEqualTo(day);
        await Assert.That(own[0].GetProperty("time").GetInt64()).IsEqualTo(3_600_000L);
        await Assert.That(own[1].GetProperty("leftAt").GetDateTimeOffset()).IsEqualTo(day.AddDays(1));
        await Assert.That(own[1].GetProperty("time").GetInt64()).IsEqualTo(7_200_000L);
        var visitor = activity.GetProperty("detailData").GetProperty(location).EnumerateArray()
            .Single(row => row.GetProperty("userId").GetString() == guest.Id);
        await Assert.That(visitor.GetProperty("time").GetInt64()).IsEqualTo(86_400_000L);
    }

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
            app.Api.GetAsync("/1/accounts/usr_nobody/popular-groups"),
            app.Api.GetAsync("/1/accounts/usr_nobody/popular-groups/grp_x/friends"),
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
        await Assert.That((await app.GetJsonAsync(app.AccountPath("popular-groups"))).GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("popular-groups/grp_x/friends"))).GetArrayLength()).IsEqualTo(0);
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
