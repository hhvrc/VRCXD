using Microsoft.Extensions.DependencyInjection;
using System.Net;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// A single 401 used to end an account's session for good, silently stopping collection.
public sealed class SessionLossTests
{
    [Test]
    public async Task One_401_while_the_session_still_works_keeps_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Status("users/usr_flaky/mutuals", HttpStatusCode.Unauthorized, """{"error":{"message":"Missing Credentials","status_code":401}}""");

        await app.Api.GetAsync(app.AccountPath("users/usr_flaky/mutual-counts"));

        var health = await app.GetJsonAsync("/1/health");
        await Assert.That(health.GetProperty("entries").GetProperty("accounts").GetProperty("description").GetString()).DoesNotContain("session invalid");
        await using var db = app.CreateDbContext();
        await Assert.That(db.Accounts.Single(a => a.UserId == app.AccountId).SessionValid).IsTrue();
    }

    [Test]
    public async Task A_401_confirmed_by_asking_again_ends_the_session_and_health_says_so()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Status("auth/user", HttpStatusCode.Unauthorized, """{"error":{"message":"Missing Credentials","status_code":401}}""");

        await app.Api.GetAsync(app.AccountPath("profile"));

        await using (var db = app.CreateDbContext())
            await Assert.That(db.Accounts.Single(a => a.UserId == app.AccountId).SessionValid).IsFalse();
        var health = await app.GetJsonAsync("/1/health");
        await Assert.That(health.GetProperty("status").GetString()).IsEqualTo("degraded");
        await Assert.That(health.GetProperty("entries").GetProperty("accounts").GetProperty("description").GetString()).Contains("session invalid");
    }

    // Opening a user, world, avatar or group with refresh=true answered "session expired" on a 401 and
    // left the dead session in place, so the account still read as logged in and nothing tried the
    // saved password.
    [Test]
    public async Task A_401_on_a_refresh_by_id_ends_the_session_once_confirmed()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        const string gone = """{"error":{"message":"Missing Credentials","status_code":401}}""";
        app.Vrchat.Status("users/usr_refresh_401", HttpStatusCode.Unauthorized, gone);
        app.Vrchat.Status("auth/user", HttpStatusCode.Unauthorized, gone);

        var (status, type) = await VrcxScenario.ProblemAsync(app.Api.GetAsync($"/1/users/usr_refresh_401?refresh=true&account={app.AccountId}"));

        await Assert.That(type).IsEqualTo("Vrchat.SessionExpired");
        await Assert.That(status).IsEqualTo(HttpStatusCode.Conflict);
        app.Vrchat.AssertCalled("GET", "users/usr_refresh_401");
        await using var db = app.CreateDbContext();
        await Assert.That(db.Accounts.Single(a => a.UserId == app.AccountId).SessionValid).IsFalse();
    }

    // The pipeline connection of an account that logged out stayed open until VRChat closed it, and
    // every frame it still carried was stored.
    [Test]
    public async Task Logging_out_ends_what_lives_with_the_session_and_a_frame_that_comes_after_stores_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice", u => u.OnlineAt("wrld_logout:1~region(eu)"));
        var bob = app.Vrchat.User("usr_bob", "Bob");
        await app.LoginAsync();
        var sessions = app.Services.GetRequiredService<VRCX.Common.Services.Sessions.IAccountSessionManager>();
        var client = sessions.Require(app.AccountId!);
        await Assert.That(client.Disposed.IsCancellationRequested).IsFalse();
        async Task<(int Presence, int Notifications)> StoredAsync()
        {
            await using var db = app.CreateDbContext();
            return (db.PresenceEvents.Count(e => e.UserId == alice.Id), db.Notifications.Count(n => n.OwnerUserId == app.AccountId));
        }
        var before = await StoredAsync();

        var logout = await app.Api.DeleteAsync(app.AccountPath("session"));
        await VrcxScenario.EnsureSuccessAsync(logout, "logout");

        // What the pipeline loop reads with: cancelled, so the socket closes now.
        await Assert.That(client.Disposed.IsCancellationRequested).IsTrue();
        await Assert.That(sessions.Get(app.AccountId!)).IsNull();

        // Frames that were already on their way.
        var calls = app.Vrchat.Calls.Count;
        await app.Pipeline.FriendLocationAsync(alice, "wrld_logout:2~region(eu)");
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", bob, n => n.Message("can I join")));
        await Assert.That(await StoredAsync()).IsEqualTo(before);
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(calls);
    }

    // On an unstable network the app logged itself out every few hours. Requests that never reach
    // VRChat say nothing about the session, which works again when the network does.
    [Test, Regressions.Issue(1430)]
    public async Task Issue_1430_a_network_that_drops_does_not_log_the_account_out()
    {
        await using var app = await VrcxScenario.StartAsync();
        var world = app.Vrchat.World("wrld_far", "Far");
        await app.LoginAsync();
        var down = true;
        HttpResponseMessage Answer(System.Text.Json.Nodes.JsonObject body) => down
            ? throw new HttpRequestException("No such host is known.")
            : VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(body.DeepClone());
        app.Vrchat.On("GET", "auth/user", _ => Answer(app.Vrchat.Me!.Json));
        app.Vrchat.On("GET", "worlds/wrld_far", _ => Answer(world.Json));

        await Assert.That((await app.Api.GetAsync(app.AccountPath("worlds/wrld_far/live"))).IsSuccessStatusCode).IsFalse();
        await app.Api.PostAsync(app.AccountPath("sync"), null);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsGreaterThan(0);

        async Task<bool> ValidAsync() => (await app.GetJsonAsync("/1/accounts")).EnumerateArray().Single().GetProperty("sessionValid").GetBoolean();
        await Assert.That(await ValidAsync()).IsTrue();
        down = false;
        await Assert.That((await app.Api.GetAsync(app.AccountPath("worlds/wrld_far/live"))).IsSuccessStatusCode).IsTrue();
        await Assert.That(await ValidAsync()).IsTrue();
    }
}
