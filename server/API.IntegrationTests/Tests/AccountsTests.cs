using VRCX.Testing.FakeVrchat;
using VRCX.Common.Services.Sessions;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json.Nodes;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The API token, the health check, logging in and out, and the problems the API answers with.
public sealed class AccountsTests
{
    private const string Me = """
        {"id":"usr_me","displayName":"Me","username":"me","status":"active","tags":["system_trust_trusted"],
         "onlineFriends":["usr_a"],"activeFriends":[],"friendGroupNames":["group_0"],"homeLocation":"wrld_home"}
        """;

    [Test]
    public async Task Without_the_api_token_everything_is_401()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.CreateClient(authenticated: false);
        var response = await client.GetAsync("/1/accounts");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That(response.Content.Headers.ContentType?.MediaType).IsEqualTo("application/problem+json");
    }

    [Test]
    public async Task Health_reports_the_database()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.CreateClient(authenticated: false);
        var response = await client.GetAsync("/1/health");
        await VrcxScenario.EnsureSuccessAsync(response, "GET /1/health");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(body.GetProperty("entries").TryGetProperty("database", out _)).IsTrue();
    }

    [Test]
    public async Task The_openapi_document_is_served()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.CreateClient(authenticated: false);
        var response = await client.GetAsync("/openapi/1.json");
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var document = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(document.GetProperty("paths").TryGetProperty("/1/users/{userId}/history", out _)).IsTrue();
    }

    [Test]
    public async Task Login_then_friends_then_logout()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat
            .Json("auth/user", Me)
            .Json("auth/user/friends?offline=false&n=100&offset=0", """[{"id":"usr_a","displayName":"Alice","location":"wrld_x:1~region(eu)","tags":["system_trust_veteran"]}]""")
            .Json("auth/user/friends?offline=true&n=100&offset=0", """[{"id":"usr_b","displayName":"Bob","location":"offline","tags":[]}]""")
            .Json("users/usr_me/groups", "[]")
            .Json("favorite/groups?n=100", "[]")
            .Json("favorites?n=100&offset=0", "[]")
            .Json("auth/user/playermoderations", "[]")
            .Json("userNotes?n=100&offset=0", "[]")
            .Json("auth/user/notifications?n=100&offset=0", "[]")
            .Json("notifications?n=100&offset=0", "[]")
            .Json("logout", "{}");
        using var client = app.CreateClient();

        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "me", password = "pw" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var loginBody = await login.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(loginBody.GetProperty("status").GetString()).IsEqualTo("loggedIn");
        await Assert.That(loginBody.GetProperty("userId").GetString()).IsEqualTo("usr_me");

        var accounts = await client.GetFromJsonAsync<JsonElement>("/1/accounts");
        var account = accounts.EnumerateArray().Single(a => a.GetProperty("userId").GetString() == "usr_me");
        await Assert.That(account.GetProperty("connected").GetBoolean()).IsTrue();

        var sync = await client.PostAsync("/1/accounts/usr_me/sync", null);
        await Assert.That(sync.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        var friends = await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_me/friends");
        var names = friends.EnumerateArray().Select(f => f.GetProperty("displayName").GetString()!).ToList();
        await Assert.That(names).IsEquivalentTo(new[] { "Alice", "Bob" });
        var alice = friends.EnumerateArray().Single(f => f.GetProperty("userId").GetString() == "usr_a");
        // Alice was in the current user's onlineFriends list and in an instance: presence followed.
        await Assert.That(alice.GetProperty("state").GetString()).IsEqualTo("online");
        await Assert.That(alice.GetProperty("trustLevel").GetString()).IsEqualTo("Trusted User");

        var instance = await client.GetFromJsonAsync<JsonElement>("/1/instances/wrld_x:1~region(eu)");
        await Assert.That(instance.GetProperty("present").EnumerateArray().Single().GetProperty("userId").GetString()).IsEqualTo("usr_a");

        var log = await client.GetFromJsonAsync<JsonElement>("/1/accounts/usr_me/friend-log");
        // The first sync is the starting point, so nobody counts as a new friend yet.
        await Assert.That(log.GetArrayLength()).IsEqualTo(0);

        var logout = await client.DeleteAsync("/1/accounts/usr_me/session");
        await Assert.That(logout.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        var after = await client.GetFromJsonAsync<JsonElement>("/1/accounts");
        var mine = after.EnumerateArray().Single(a => a.GetProperty("userId").GetString() == "usr_me");
        await Assert.That(mine.GetProperty("sessionValid").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task Bad_credentials_are_a_401_problem()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Status("auth/user", HttpStatusCode.Unauthorized, """{"error":{"message":"Invalid Username/Email or Password","status_code":401}}""");
        using var client = app.CreateClient();

        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "me", password = "nope" });

        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        var problem = await login.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("Login.InvalidCredentials");
    }

    [Test]
    public async Task Validation_errors_are_problem_details()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.CreateClient();
        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "", password = "" });
        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = await login.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("Validation.Error");
    }

    [Test]
    public async Task Unknown_user_is_404_and_refresh_needs_an_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.CreateClient();
        var missing = await client.GetAsync("/1/users/usr_nobody");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var problem = await missing.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("User.NotFound");
    }

    // Logging in from a new place failed with no hint that VRChat had sent an e-mail to approve it.
    // The problem carries VRChat's own words, which the login page shows.
    [Test, Regressions.Issue(1866)]
    public async Task Issue_1866_a_login_from_a_new_place_says_to_check_the_email()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string Message = "It looks like you're logging in from somewhere new! Check your email for a message from VRChat.";
        app.Vrchat.Fail("GET", "auth/user", HttpStatusCode.Unauthorized, Message);
        using var client = app.CreateClient();

        var login = await client.PostAsJsonAsync("/1/accounts/login", new { username = "me", password = "pw" });

        await Assert.That(login.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()).IsEqualTo(Message);
    }

    // A first start could fail because the database was upgraded before its tables existed. A
    // server given an empty database creates them before it serves anything.
    [Test, Regressions.Pr(1804), Regressions.Issue(1813)]
    public async Task Pr_1804_a_first_start_on_an_empty_database_creates_it_and_logs_in()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { EmptyDatabase = true });
        app.Vrchat.Friend("usr_first", "Alice");

        await app.LoginAsync();

        await Assert.That((await app.GetJsonAsync(app.AccountPath("friends"))).EnumerateArray().Single().GetProperty("displayName").GetString()).IsEqualTo("Alice");
    }

    // Every start asked for the login again. The session VRChat gave is kept, so a restart goes on
    // with it and sends no password.
    [Test, Regressions.Issue(127)]
    public async Task Issue_127_a_restart_keeps_the_account_logged_in_without_the_password()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var accountId = await app.LoginAsync();
        var passwordsSent = 0;
        app.Vrchat.On("GET", "auth/user", r =>
        {
            if (r.Message.Headers.Authorization is not null) Interlocked.Increment(ref passwordsSent);
            return FakeVrchatApi.Ok(me.Json.DeepClone());
        });

        await app.RestartAsync();
        var sessions = app.Services.GetRequiredService<IAccountSessionManager>();
        await sessions.ResumeAllAsync(CancellationToken.None);

        await VrcxScenario.EventuallyAsync(() => sessions.Get(accountId) is not null, TimeSpan.FromSeconds(20));
        await Assert.That(sessions.Get(accountId)).IsNotNull();
        await Assert.That((await app.GetJsonAsync("/1/accounts")).EnumerateArray().Single().GetProperty("sessionValid").GetBoolean()).IsTrue();
        await Assert.That(passwordsSent).IsEqualTo(0);
    }

    // The verification code was asked for again every time the app was opened. What VRChat hands
    // over after a code is kept, so a restart goes on without one.
    [Test, Regressions.Issue(1441), Regressions.Issue(1136), Regressions.Issue(1153), Regressions.Issue(711), Regressions.Issue(494)]
    public async Task Issue_1441_a_restart_does_not_ask_for_the_two_factor_code_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var codesAskedFor = 0;
        app.Vrchat.On("GET", "auth/user", r =>
        {
            if (r.Message.Headers.TryGetValues("Cookie", out var sent) && sent.Any(c => c.Contains("twoFactorAuth=remembered", StringComparison.Ordinal)))
                return FakeVrchatApi.Ok(me.Json.DeepClone());
            Interlocked.Increment(ref codesAskedFor);
            return FakeVrchatApi.Ok(new JsonObject { ["requiresTwoFactorAuth"] = new JsonArray("totp", "otp") });
        });
        app.Vrchat.On("POST", "auth/twofactorauth/totp/verify", _ =>
        {
            var verified = FakeVrchatApi.Ok(new JsonObject { ["verified"] = true });
            verified.Headers.Add("Set-Cookie", "twoFactorAuth=remembered; Path=/; Expires=Fri, 01 Jan 2100 00:00:00 GMT");
            return verified;
        });
        var login = await (await app.Api.PostAsJsonAsync("/1/accounts/login", new { username = "me", password = "pw" })).Content.ReadFromJsonAsync<JsonElement>();
        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = login.GetProperty("pendingId").GetString(), method = "totp", code = "123456" }), "2fa");
        var asked = codesAskedFor;

        await app.RestartAsync();
        var sessions = app.Services.GetRequiredService<IAccountSessionManager>();
        await sessions.ResumeAllAsync(CancellationToken.None);

        await VrcxScenario.EventuallyAsync(() => sessions.Get(me.Id) is not null, TimeSpan.FromSeconds(20));
        await Assert.That(sessions.Get(me.Id)).IsNotNull();
        await Assert.That(codesAskedFor).IsEqualTo(asked);
        await Assert.That((await app.GetJsonAsync("/1/accounts")).EnumerateArray().Single().GetProperty("sessionValid").GetBoolean()).IsTrue();
    }

    // The login ended at "Two-Factor authentication needed" with no way to enter the code, or the code was
    // refused. Each method VRChat names (the authenticator app, a recovery code, an e-mailed code) can be
    // entered, a wrong code is refused with VRChat's own answer and does not end the login, and the right
    // one logs the account in.
    [Test, Regressions.Issue(437), Regressions.Issue(466), Regressions.Issue(484), Regressions.Issue(489), Regressions.Issue(200)]
    [Arguments("totp")]
    [Arguments("otp")]
    [Arguments("emailOtp")]
    public async Task Issue_466_a_login_that_needs_two_factor_takes_the_code_by_every_method_and_then_logs_in(string method)
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        app.Vrchat.TwoFactorCode = "123456";
        app.Vrchat.TwoFactorMethods = [method];

        var login = await (await app.Api.PostAsJsonAsync("/1/accounts/login", new { username = "me", password = "pw" })).Content.ReadFromJsonAsync<JsonElement>();
        var pending = login.GetProperty("pendingId").GetString();
        var wrong = await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = pending, method, code = "000000" });
        var right = await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = pending, method, code = "123456" });

        await Assert.That(login.GetProperty("status").GetString()).IsEqualTo("needsTwoFactor");
        await Assert.That(login.GetProperty("methods").EnumerateArray().Select(m => m.GetString())).Contains(method);
        await Assert.That(wrong.IsSuccessStatusCode).IsFalse();
        await VrcxScenario.EnsureSuccessAsync(right, "2fa");
        await Assert.That((await app.GetJsonAsync("/1/accounts")).EnumerateArray().Single().GetProperty("userId").GetString()).IsEqualTo(me.Id);
    }

    // Logging in with 2FA turned off again (the account was set back) must go straight through.
    [Test, Regressions.Issue(442)]
    public async Task Issue_442_a_login_with_two_factor_turned_off_needs_no_code()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();

        var login = await (await app.Api.PostAsJsonAsync("/1/accounts/login", new { username = "me", password = "pw" })).Content.ReadFromJsonAsync<JsonElement>();

        await Assert.That(login.GetProperty("status").GetString()).IsNotEqualTo("needsTwoFactor");
    }

    // Logging in failed, or no e-mail code arrived, until the saved account was removed: the old
    // session's cookies went along with the password. A password login starts with none.
    [Test, Regressions.Issue(1253), Regressions.Issue(1345)]
    public async Task Issue_1253_logging_in_again_sends_none_of_the_old_sessions_cookies()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var seen = new System.Collections.Concurrent.ConcurrentQueue<(bool Password, bool Cookie)>();
        app.Vrchat.On("GET", "auth/user", r =>
        {
            seen.Enqueue((r.Message.Headers.Authorization is not null, r.Message.Headers.Contains("Cookie")));
            var answer = FakeVrchatApi.Ok(me.Json.DeepClone());
            answer.Headers.Add("Set-Cookie", "auth=authcookie_stale; Path=/; Expires=Fri, 01 Jan 2100 00:00:00 GMT");
            return answer;
        });
        await app.LoginAsync();
        // The session holds its cookie and sends it on everything else.
        await Assert.That(seen.Any(s => !s.Password && s.Cookie)).IsTrue();

        await app.LoginAsync();

        var logins = seen.Where(s => s.Password).ToList();
        await Assert.That(logins.Count).IsEqualTo(2);
        await Assert.That(logins.Any(s => s.Cookie)).IsFalse();
    }

    // Using a second VRChat account meant logging out of the first, or running VRCX twice. The
    // server keeps every account logged in at once, each with its own friends.
    [Test, Regressions.Issue(1170)]
    public async Task Issue_1170_a_second_account_logs_in_without_logging_the_first_out()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe("usr_first_account", "First");
        app.Vrchat.Friend("usr_first_friend", "Alice");
        await app.LoginAsync();

        app.Vrchat.Unfriend("usr_first_friend");
        app.Vrchat.SetMe("usr_second_account", "Second");
        app.Vrchat.Friend("usr_second_friend", "Bob");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync("/1/accounts/login", new { username = "second", password = "pw" }), "second login");

        var accounts = (await app.GetJsonAsync("/1/accounts")).EnumerateArray()
            .Select(a => (a.GetProperty("userId").GetString()!, a.GetProperty("sessionValid").GetBoolean())).ToList();
        await Assert.That(accounts).IsEquivalentTo([("usr_first_account", true), ("usr_second_account", true)]);
        async Task<List<string>> FriendsOfAsync(string account) =>
            (await app.GetJsonAsync($"/1/accounts/{account}/friends")).EnumerateArray().Select(f => f.GetProperty("displayName").GetString()!).ToList();
        await Assert.That(await FriendsOfAsync("usr_first_account")).IsEquivalentTo(["Alice"]);
        await Assert.That(await FriendsOfAsync("usr_second_account")).IsEquivalentTo(["Bob"]);
    }
}
