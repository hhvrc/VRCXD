using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// The login page's QR login (VRChat's device code) and Forgot Password.
public sealed class DeviceLoginTests
{
    // Users wanted to log in without typing their password, with VRChat's QR code.
    [Test, Regressions.Issue(1931)]
    public async Task Issue_1931_a_QR_login_waits_for_approval_then_logs_the_account_in()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        app.Vrchat.Json("config", """{"clientApiKey":"x"}""");
        app.Vrchat.Json("POST", "auth/device/code", """{"deviceCode":"dev-123","verificationUrlComplete":"https://vrchat.com/device?code=ABCD","interval":5,"expiresIn":300}""");
        var approved = false;
        app.Vrchat.On("POST", "auth/device/status", r => r.Json?["deviceCode"]?.GetValue<string>() != "dev-123"
            ? FakeVrchatApi.Error(HttpStatusCode.BadRequest, "deviceCode is required")
            : approved
            ? FakeVrchatApi.Response(HttpStatusCode.OK, """{"user":{"id":"usr_me"}}""")
            : FakeVrchatApi.Error(HttpStatusCode.BadRequest, "authorization_pending"));

        var start = await app.Api.PostAsync("/1/accounts/login/device", null);
        await VrcxScenario.EnsureSuccessAsync(start, "start");
        var code = await start.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(code.GetProperty("verificationUrl").GetString()).IsEqualTo("https://vrchat.com/device?code=ABCD");
        await Assert.That(code.GetProperty("interval").GetInt32()).IsEqualTo(5);
        var pendingId = code.GetProperty("pendingId").GetString()!;

        var waiting = await app.Api.PostAsync($"/1/accounts/login/device/{pendingId}", null);
        await Assert.That((await waiting.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString()).IsEqualTo("pending");

        approved = true;
        var done = await app.Api.PostAsync($"/1/accounts/login/device/{pendingId}", null);
        var body = await done.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(body.GetProperty("status").GetString()).IsEqualTo("loggedIn");
        await Assert.That(body.GetProperty("userId").GetString()).IsEqualTo("usr_me");

        var accounts = await app.Api.GetFromJsonAsync<JsonElement>("/1/accounts");
        await Assert.That(accounts.EnumerateArray().Any(a => a.GetProperty("userId").GetString() == "usr_me" && a.GetProperty("connected").GetBoolean())).IsTrue();
        // Used up: the same pendingId is unknown now.
        var again = await app.Api.PostAsync($"/1/accounts/login/device/{pendingId}", null);
        await Assert.That(again.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task An_abandoned_or_expired_QR_login_is_gone()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("config", "{}");
        app.Vrchat.Json("POST", "auth/device/code", """{"deviceCode":"dev-1","verificationUrlComplete":"https://vrchat.com/device?code=A","interval":5,"expiresIn":300}""");
        app.Vrchat.Fail("POST", "auth/device/status", HttpStatusCode.BadRequest, "expired_token");

        var first = (await (await app.Api.PostAsync("/1/accounts/login/device", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pendingId").GetString();
        var expired = await app.Api.PostAsync($"/1/accounts/login/device/{first}", null);
        await Assert.That(expired.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That((await app.Api.PostAsync($"/1/accounts/login/device/{first}", null)).StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var second = (await (await app.Api.PostAsync("/1/accounts/login/device", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pendingId").GetString();
        await Assert.That((await app.Api.DeleteAsync($"/1/accounts/login/device/{second}")).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That((await app.Api.PostAsync($"/1/accounts/login/device/{second}", null)).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Forgot_password_asks_VRChat_to_mail_the_address()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("PUT", "auth/password", """{"success":{"message":"ok"}}""");

        var reset = await app.Api.PostAsJsonAsync("/1/accounts/login/password-reset", new { email = " me@example.com " });

        await Assert.That(reset.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.AssertCalled("PUT", "auth/password").Json?["email"]?.GetValue<string>()).IsEqualTo("me@example.com");
        var bad = await app.Api.PostAsJsonAsync("/1/accounts/login/password-reset", new { email = "not-an-address" });
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    // The address is shown as a QR code for a signed-in phone to open: only VRChat's own is handed on.
    [Test]
    [Arguments("http://vrchat.com/device?code=A")]
    [Arguments("https://vrchat.com.example.test/device?code=A")]
    [Arguments("https://notvrchat.com/device?code=A")]
    [Arguments("https://vrchat.com@example.test/device?code=A")]
    [Arguments("https://vrchat.com:8443/device?code=A")]
    [Arguments("javascript:alert(1)")]
    [Arguments("")]
    public async Task A_verification_address_that_is_not_https_on_vrchats_site_is_not_handed_out(string address)
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("config", "{}");
        app.Vrchat.Json("POST", "auth/device/code", new System.Text.Json.Nodes.JsonObject { ["deviceCode"] = "dev-bad", ["verificationUrlComplete"] = address, ["interval"] = 5, ["expiresIn"] = 300 }.ToJsonString());

        var start = await app.Api.PostAsync("/1/accounts/login/device", null);

        await Assert.That(start.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That(await start.Content.ReadAsStringAsync()).DoesNotContain("pendingId");
        await Assert.That(Sessions(app).PendingLoginCount).IsEqualTo(0);
    }

    [Test]
    [Arguments(0, 0, 5, 300)]
    [Arguments(1, 60, 5, 60)]
    [Arguments(7, 300, 7, 300)]
    [Arguments(3600, 86400, 60, 300)]
    [Arguments(-1, -1, 5, 300)]
    public async Task The_polling_interval_and_the_codes_life_are_kept_within_bounds(int interval, int expiresIn, int expectedInterval, int expectedExpiresIn)
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("config", "{}");
        app.Vrchat.Json("POST", "auth/device/code", $$"""{"deviceCode":"dev-times","verificationUrlComplete":"https://vrchat.com/device?code=A","interval":{{interval}},"expiresIn":{{expiresIn}}}""");

        var code = await (await app.Api.PostAsync("/1/accounts/login/device", null)).Content.ReadFromJsonAsync<JsonElement>();

        await Assert.That(code.GetProperty("interval").GetInt32()).IsEqualTo(expectedInterval);
        await Assert.That(code.GetProperty("expiresIn").GetInt32()).IsEqualTo(expectedExpiresIn);
    }

    // A QR login nobody approved, or a 2FA prompt whose page was closed, kept its client for as long
    // as the server ran.
    [Test]
    public async Task A_QR_login_is_gone_once_its_code_has_run_out()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Json("config", "{}");
        app.Vrchat.Json("POST", "auth/device/code", """{"deviceCode":"dev-old","verificationUrlComplete":"https://vrchat.com/device?code=A","interval":5,"expiresIn":120}""");
        app.Vrchat.Fail("POST", "auth/device/status", HttpStatusCode.BadRequest, "authorization_pending");
        var pendingId = (await (await app.Api.PostAsync("/1/accounts/login/device", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pendingId").GetString();
        await Assert.That((await (await app.Api.PostAsync($"/1/accounts/login/device/{pendingId}", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString()).IsEqualTo("pending");

        app.Time.Advance(TimeSpan.FromSeconds(121));
        var polls = app.Vrchat.CountOf("POST", "auth/device/status");

        await Assert.That((await app.Api.PostAsync($"/1/accounts/login/device/{pendingId}", null)).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(app.Vrchat.CountOf("POST", "auth/device/status")).IsEqualTo(polls);
        await Assert.That(Sessions(app).PendingLoginCount).IsEqualTo(0);
    }

    [Test]
    public async Task A_login_waiting_for_its_2fa_code_is_gone_after_an_hour_and_the_next_login_clears_the_old_ones()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        app.Vrchat.TwoFactorCode = "123456";
        var body = new { username = (string?)me.Json["username"] ?? "me", password = "test-password" };
        async Task<string> StartAsync() =>
            (await (await app.Api.PostAsJsonAsync("/1/accounts/login", body)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pendingId").GetString()!;

        var first = await StartAsync();
        var second = await StartAsync();
        await Assert.That(Sessions(app).PendingLoginCount).IsEqualTo(2);

        app.Time.Advance(VRCX.Common.Services.Sessions.AccountSessionManager.TwoFactorWait + TimeSpan.FromSeconds(1));
        var late = await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = first, method = "totp", code = "123456" });
        await Assert.That(late.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That((await late.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Login.UnknownAttempt");

        // The other one nobody came back to goes when the next login starts waiting.
        var third = await StartAsync();
        await Assert.That(Sessions(app).PendingLoginCount).IsEqualTo(1);
        await Assert.That((await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = second, method = "totp", code = "123456" })).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        var verified = await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = third, method = "totp", code = "123456" });
        await Assert.That((await verified.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString()).IsEqualTo("loggedIn");
        await Assert.That(Sessions(app).PendingLoginCount).IsEqualTo(0);
    }

    private static VRCX.Common.Services.Sessions.AccountSessionManager Sessions(VrcxScenario app) =>
        (VRCX.Common.Services.Sessions.AccountSessionManager)app.Services.GetRequiredService<VRCX.Common.Services.Sessions.IAccountSessionManager>();
}
