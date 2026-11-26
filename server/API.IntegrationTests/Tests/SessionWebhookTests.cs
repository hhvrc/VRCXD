using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Accounts;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Live;
using VRCX.Common.Services.Sessions;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;
using VRCX.Testing.Infrastructure;

namespace VRCX.API.IntegrationTests.Tests;

// The owner's webhook: an account that stops being collected is reported out of band, since a
// server that is always on is one nobody is looking at. Every webhook here ends at the scenario's
// receiver (app.Webhooks); nothing is resolved or sent anywhere.
public sealed class SessionWebhookTests
{
    private const string Password = "test-saved-pass-1";
    private const string Secret = "s3cr3t-webhook-token-WxYz";
    private const string Url = "https://hooks.test/api/webhooks/123456789012345678/" + Secret;
    private const string Masked = "hooks.test/...WxYz";

    private static async Task<string> LoginAsync(VrcxScenario app, bool save)
    {
        var me = app.Vrchat.Me ?? app.Vrchat.SetMe();
        var syncs = app.Syncs.Started;
        var response = await app.Api.PostAsJsonAsync("/1/accounts/login", new { username = (string?)me.Json["username"] ?? "me", password = Password, saveCredentials = save });
        await VrcxScenario.EnsureSuccessAsync(response, "login");
        // The sync a login starts must be done before a test ends the session.
        await app.Syncs.WaitAsync(syncs, TimeSpan.FromSeconds(30));
        return me.Id;
    }

    // VRChat with the session's cookies gone, as SavedCredentialsTests has it: auth/user without a
    // password answers 401 until a password login works again; what that answers is up to the test.
    private sealed class ExpiringSession
    {
        public bool Expired = true;
        public int PasswordLogins;
    }

    private static ExpiringSession ExpireSession(VrcxScenario app, Func<FakeRequest, HttpResponseMessage?>? onPassword = null)
    {
        var session = new ExpiringSession();
        app.Vrchat.On("GET", "auth/user", r =>
        {
            if (r.Message.Headers.Authorization is not { Scheme: "Basic" })
                return session.Expired ? FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Missing Credentials") : FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
            Interlocked.Increment(ref session.PasswordLogins);
            if (onPassword?.Invoke(r) is { } answer) return answer;
            session.Expired = false;
            return FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
        });
        return session;
    }

    private static readonly Func<FakeRequest, HttpResponseMessage?> Down = _ => FakeVrchatApi.Error(HttpStatusCode.ServiceUnavailable, "down");
    private static readonly Func<FakeRequest, HttpResponseMessage?> WantsCode = _ => FakeVrchatApi.Ok(new JsonObject { ["requiresTwoFactorAuth"] = new JsonArray("totp", "otp") });
    private static readonly Func<FakeRequest, HttpResponseMessage?> RefusesPassword = _ => FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Invalid Username/Email or Password");

    /// <summary>What ends the session: any request that makes the server ask VRChat who it is.</summary>
    private static Task LoseSessionAsync(VrcxScenario app, string accountId) => app.Api.GetAsync($"/1/accounts/{accountId}/profile");

    private static async Task<JsonElement> SaveWebhookAsync(VrcxScenario app, string accountId, string? url = Url, string format = "plain", bool enabled = true)
    {
        var response = await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/webhook", new { enabled, format, url });
        await VrcxScenario.EnsureSuccessAsync(response, "save webhook");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> TestWebhookAsync(VrcxScenario app, string accountId)
    {
        var response = await app.Api.PostAsync($"/1/accounts/{accountId}/webhook/test", null);
        await VrcxScenario.EnsureSuccessAsync(response, "test webhook");
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<JsonElement> SessionStatusAsync(VrcxScenario app, string accountId)
    {
        var accounts = await app.GetJsonAsync("/1/accounts");
        return accounts.EnumerateArray().Single(a => a.GetProperty("userId").GetString() == accountId).GetProperty("session");
    }

    /// <summary>The account's session status once <paramref name="ready"/> holds; what is sent is recorded just after it arrives.</summary>
    private static async Task<JsonElement> SessionStatusAsync(VrcxScenario app, string accountId, Func<JsonElement, bool> ready)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            var status = await SessionStatusAsync(app, accountId);
            if (ready(status) || DateTime.UtcNow > deadline) return status;
            await Task.Delay(50);
        }
    }

    /// <summary>The API leaves a null value out of its JSON.</summary>
    private static bool Absent(JsonElement json, string property) => !json.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null;

    private static bool Sent(JsonElement status, string @event) =>
        status.TryGetProperty("lastWebhookDelivery", out var last) && last.GetProperty("event").GetString() == @event;

    private static string Field(ReceivedWebhook webhook, string name) =>
        webhook.Json.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("name").GetString() == name).GetProperty("value").GetString()!;

    private static int Count(VrcxScenario app, string @event) => app.Webhooks.Received.Count(r => r.Event == @event);

    private static void NoWaits(VrcxScenario app) => app.Services.GetRequiredService<WebhookSender>().RetryDelays = [TimeSpan.Zero, TimeSpan.Zero];

    private static AccountSessionManager Ladder(VrcxScenario app, TimeSpan step)
    {
        var sessions = (AccountSessionManager)app.Services.GetRequiredService<IAccountSessionManager>();
        sessions.AutoLoginRetryLadder = [step];
        return sessions;
    }

    private static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0 || haystack.AsSpan().IndexOf(Encoding.Unicode.GetBytes(needle)) >= 0;

    // ---- the address is a secret -------------------------------------------

    [Test]
    public async Task The_address_is_stored_encrypted_and_only_ever_shown_masked()
    {
        await using var app = await VrcxScenario.StartAsync(new() { EnableMcp = true });
        var accountId = await LoginAsync(app, save: false);
        var responses = new List<string>();
        async Task<string> RawAsync(HttpResponseMessage response)
        {
            var body = await response.Content.ReadAsStringAsync();
            responses.Add(body);
            return body;
        }

        var saved = JsonDocument.Parse(await RawAsync(await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/webhook", new { enabled = true, format = "plain", url = Url }))).RootElement;
        var read = JsonDocument.Parse(await RawAsync(await app.Api.GetAsync($"/1/accounts/{accountId}/webhook"))).RootElement;
        await RawAsync(await app.Api.PostAsync($"/1/accounts/{accountId}/webhook/test", null));
        // A failed delivery and a refused one say why without saying where.
        NoWaits(app);
        app.Webhooks.AnswerNext(HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError, HttpStatusCode.InternalServerError);
        await RawAsync(await app.Api.PostAsync($"/1/accounts/{accountId}/webhook/test", null));
        app.Webhooks.Resolve("hooks.test", "10.0.0.5");
        await RawAsync(await app.Api.PostAsync($"/1/accounts/{accountId}/webhook/test", null));
        await RawAsync(await app.Api.GetAsync($"/1/accounts/{accountId}/webhook"));
        await RawAsync(await app.Api.GetAsync("/1/accounts"));
        await RawAsync(await app.Api.GetAsync($"/1/accounts/{accountId}/settings"));
        await RawAsync(await app.Api.GetAsync("/1/health"));
        // Switching it off keeps the address, and still does not show it.
        await RawAsync(await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/webhook", new { enabled = false, format = "discord" }));
        await using (var mcp = await app.ConnectMcpAsync())
            responses.Add(JsonSerializer.Serialize((await mcp.CallToolAsync("list_accounts")).StructuredContent));

        await Assert.That(saved.GetProperty("url").GetString()).IsEqualTo(Masked);
        await Assert.That(saved.GetProperty("configured").GetBoolean()).IsTrue();
        await Assert.That(read.GetProperty("url").GetString()).IsEqualTo(Masked);
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(4);
        await Assert.That(app.Webhooks.Received[0].Url.AbsoluteUri).IsEqualTo(Url);
        foreach (var body in responses)
            await Assert.That(body).DoesNotContain(Secret).And.DoesNotContain("123456789012345678");
        // Not in the log either, whatever happened to the delivery.
        await Assert.That(app.Logs.All.Any(l => l.Message.Contains("webhook", StringComparison.OrdinalIgnoreCase))).IsTrue();
        foreach (var line in app.Logs.All.Select(l => l.ToString()))
            await Assert.That(line).DoesNotContain(Secret).And.DoesNotContain("123456789012345678").And.DoesNotContain("/api/webhooks");
        await using var db = app.CreateDbContext();
        var row = await db.AccountWebhooks.AsNoTracking().SingleAsync(w => w.AccountId == accountId);
        await Assert.That(Contains(row.UrlSecret!, Secret)).IsFalse();
        await Assert.That(Contains(row.UrlSecret!, "hooks.test")).IsFalse();
        await Assert.That(row.UrlHint).IsEqualTo(Masked);
        await Assert.That(row.LastDeliveryResult!).DoesNotContain(Secret);
        await Assert.That(JsonSerializer.Serialize((await db.Accounts.AsNoTracking().SingleAsync(a => a.UserId == accountId)).Settings)).DoesNotContain(Secret);
    }

    [Test]
    public async Task A_null_address_keeps_the_saved_one_and_an_empty_one_removes_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);

        var kept = await SaveWebhookAsync(app, accountId, url: null, format: "discord", enabled: false);
        await TestWebhookAsync(app, accountId);
        var removed = await SaveWebhookAsync(app, accountId, url: "", format: "discord", enabled: true);
        var afterRemoval = await app.Api.PostAsync($"/1/accounts/{accountId}/webhook/test", null);

        await Assert.That(kept.GetProperty("url").GetString()).IsEqualTo(Masked);
        await Assert.That(kept.GetProperty("format").GetString()).IsEqualTo("discord");
        await Assert.That(kept.GetProperty("enabled").GetBoolean()).IsFalse();
        // The test button works with the switch off, in the format chosen.
        var sent = app.Webhooks.Received.Single();
        await Assert.That(sent.Url.AbsoluteUri).IsEqualTo(Url);
        await Assert.That(sent.Json.GetProperty("embeds")[0].GetProperty("title").GetString()).IsEqualTo("VRCXD test message");
        await Assert.That(removed.GetProperty("configured").GetBoolean()).IsFalse();
        await Assert.That(removed.GetProperty("url").GetString()).IsEqualTo("");
        await Assert.That(afterRemoval.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That((await afterRemoval.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Webhook.NotConfigured");
    }

    [Test]
    public async Task The_test_button_sends_the_test_event_and_its_result_is_the_last_delivery()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        var before = await app.GetJsonAsync($"/1/accounts/{accountId}/webhook");
        await SaveWebhookAsync(app, accountId);

        var result = await TestWebhookAsync(app, accountId);

        await Assert.That(before.GetProperty("configured").GetBoolean()).IsFalse();
        await Assert.That(Absent(before, "lastDelivery")).IsTrue();
        await Assert.That(result.GetProperty("delivered").GetBoolean()).IsTrue();
        await Assert.That(result.GetProperty("event").GetString()).IsEqualTo("test");
        var sent = app.Webhooks.Received.Single();
        await Assert.That(sent.Event).IsEqualTo("test");
        await Assert.That(sent.Json.GetProperty("severity").GetString()).IsEqualTo("info");
        await Assert.That(Field(sent, "Account")).IsEqualTo(app.Vrchat.Me!.DisplayName);
        var last = (await app.GetJsonAsync($"/1/accounts/{accountId}/webhook")).GetProperty("lastDelivery");
        await Assert.That(last.GetProperty("event").GetString()).IsEqualTo("test");
        await Assert.That(last.GetProperty("delivered").GetBoolean()).IsTrue();
        await Assert.That((await SessionStatusAsync(app, accountId)).GetProperty("lastWebhookDelivery").GetProperty("result").GetString()).Contains("204");
    }

    [Test]
    public async Task An_unknown_account_or_format_is_refused()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);

        var noAccount = await app.Api.GetAsync("/1/accounts/usr_nobody/webhook");
        var noAccountSave = await app.Api.PutAsJsonAsync("/1/accounts/usr_nobody/webhook", new { enabled = true, format = "plain", url = Url });
        var noAccountTest = await app.Api.PostAsync("/1/accounts/usr_nobody/webhook/test", null);
        var badFormat = await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/webhook", new { enabled = true, format = "slack", url = Url });
        var noAddress = await app.Api.PostAsync($"/1/accounts/{accountId}/webhook/test", null);

        await Assert.That(noAccount.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(noAccountSave.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(noAccountTest.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        await Assert.That(badFormat.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await badFormat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Webhook.UnknownFormat");
        await Assert.That(noAddress.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.AccountWebhooks.AnyAsync()).IsFalse();
    }

    // ---- where the server will post ------------------------------------------

    [Test]
    [Arguments("http://hooks.test/in")]
    [Arguments("https://user:pass@hooks.test/in")]
    [Arguments("https://127.0.0.1/in")]
    [Arguments("https://10.0.0.5/in")]
    [Arguments("https://192.168.1.20:8443/in")]
    [Arguments("https://169.254.169.254/latest/meta-data/")]
    [Arguments("https://[::1]/in")]
    [Arguments("not a url")]
    public async Task An_address_the_server_will_not_post_to_is_refused_when_saved(string url)
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);

        var response = await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/webhook", new { enabled = true, format = "plain", url });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("Webhook.InvalidUrl");
        await Assert.That(problem.GetProperty("detail").GetString()).IsNotEmpty();
        await using var db = app.CreateDbContext();
        await Assert.That(await db.AccountWebhooks.AnyAsync()).IsFalse();
        await Assert.That(app.Webhooks.Resolved).IsEmpty();
    }

    [Test]
    [Arguments("10.0.0.5")]
    [Arguments("127.0.0.1")]
    [Arguments("169.254.169.254")]
    [Arguments("fd12:3456:789a::1")]
    [Arguments("::ffff:192.168.1.20")]
    public async Task A_name_that_points_inside_is_not_posted_to(string address)
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        // The name looked harmless when it was saved; what counts is where it points when a message goes out.
        app.Webhooks.Resolve("hooks.test", "203.0.113.10", address);

        var result = await TestWebhookAsync(app, accountId);

        await Assert.That(result.GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(result.GetProperty("result").GetString()).IsNotEmpty();
        await Assert.That(app.Webhooks.Resolved).Contains("hooks.test");
        await Assert.That(app.Webhooks.Received).IsEmpty();
    }

    [Test]
    public async Task A_redirect_is_a_failure_that_is_neither_followed_nor_tried_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        NoWaits(app);
        app.Webhooks.AnswerNext(_ =>
        {
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://elsewhere.test/in");
            return redirect;
        });

        var result = await TestWebhookAsync(app, accountId);

        await Assert.That(result.GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(result.GetProperty("result").GetString()).Contains("302");
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(1);
        await Assert.That(app.Webhooks.Received.All(r => r.Url.Host == "hooks.test")).IsTrue();
    }

    // ---- retries ---------------------------------------------------------------

    [Test]
    public async Task A_5xx_a_429_and_no_answer_are_tried_again_and_Retry_After_is_waited_for()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        NoWaits(app);
        app.Webhooks.AnswerNext(
            _ => new HttpResponseMessage(HttpStatusCode.BadGateway),
            _ =>
            {
                var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(1));
                return limited;
            });

        var result = await TestWebhookAsync(app, accountId);

        var received = app.Webhooks.Received;
        await Assert.That(result.GetProperty("delivered").GetBoolean()).IsTrue();
        await Assert.That(received.Count).IsEqualTo(3);
        // Each try carries the same message.
        await Assert.That(received.Select(r => r.Body).Distinct().Count()).IsEqualTo(1);
        await Assert.That(received[2].ReceivedAt - received[1].ReceivedAt).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(900));
        await Assert.That(received[1].ReceivedAt - received[0].ReceivedAt).IsLessThan(TimeSpan.FromMilliseconds(900));

        // No answer at all is tried again too.
        app.Webhooks.AnswerNext(_ => throw new HttpRequestException("connection refused"));
        var afterNoAnswer = await TestWebhookAsync(app, accountId);
        await Assert.That(afterNoAnswer.GetProperty("delivered").GetBoolean()).IsTrue();
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(5);
    }

    [Test]
    public async Task A_receiver_that_stays_down_is_given_up_on_and_a_4xx_is_not_tried_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        NoWaits(app);
        app.Webhooks.AnswerNext(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable);

        var down = await TestWebhookAsync(app, accountId);
        var triesWhileDown = app.Webhooks.Received.Count;
        // The fourth 503 is still queued: take it out of the way.
        await TestWebhookAsync(app, accountId);
        var before = app.Webhooks.Received.Count;
        app.Webhooks.AnswerNext(HttpStatusCode.NotFound);
        var gone = await TestWebhookAsync(app, accountId);
        // A wait longer than the server will hold a message for ends it too.
        app.Webhooks.AnswerNext(_ =>
        {
            var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            limited.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromHours(1));
            return limited;
        });
        var limitedForLong = await TestWebhookAsync(app, accountId);

        await Assert.That(down.GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(down.GetProperty("result").GetString()).Contains("503");
        await Assert.That(triesWhileDown).IsEqualTo(3);
        await Assert.That(gone.GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(gone.GetProperty("result").GetString()).Contains("404");
        await Assert.That(limitedForLong.GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(before + 2);
        var last = (await app.GetJsonAsync($"/1/accounts/{accountId}/webhook")).GetProperty("lastDelivery");
        await Assert.That(last.GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(last.GetProperty("result").GetString()).Contains("429");
    }

    // ---- session_lost and session_recovered ---------------------------------

    [Test]
    public async Task A_loss_the_first_automatic_login_repairs_is_not_reported_and_neither_is_its_return()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: true);
        await SaveWebhookAsync(app, accountId);
        await using var live = await app.ConnectLiveAsync();
        ExpireSession(app);

        await LoseSessionAsync(app, accountId);
        await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "success");
        // Past the grace too: the loss is over, so there is nothing left to report.
        app.Time.Advance(SessionAlerts.Grace + TimeSpan.FromSeconds(5));

        await app.Webhooks.AssertNoneAsync(_ => true, TimeSpan.FromSeconds(1));
        var status = await SessionStatusAsync(app, accountId);
        await Assert.That(Absent(status, "lostAt")).IsTrue();
        await Assert.That(Absent(status, "lostReason")).IsTrue();
        await Assert.That(status.GetProperty("autoLoginAttempts").GetInt32()).IsEqualTo(0);
        await Assert.That(Absent(status, "lastWebhookDelivery")).IsTrue();
    }

    [Test]
    public async Task With_no_saved_password_the_loss_is_reported_at_once_and_a_login_reports_its_return()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        ExpireSession(app);

        await LoseSessionAsync(app, accountId);

        var lost = await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
        await Assert.That(lost.Url.AbsoluteUri).IsEqualTo(Url);
        await Assert.That(lost.Json.GetProperty("severity").GetString()).IsEqualTo("error");
        await Assert.That(lost.Json.GetProperty("title").GetString()).Contains(app.Vrchat.Me!.DisplayName);
        await Assert.That(lost.Json.GetProperty("text").GetString()).Contains("No password is saved").And.Contains("log this account in again");
        await Assert.That(Field(lost, "Reason")).IsEqualTo(SessionLostReason.NoSavedPassword);
        await Assert.That(Field(lost, "Account")).IsEqualTo(app.Vrchat.Me!.DisplayName);
        var status = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));
        await Assert.That(status.GetProperty("lostAt").GetDateTimeOffset()).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-1));
        await Assert.That(status.GetProperty("lostReason").GetString()).IsEqualTo(SessionLostReason.NoSavedPassword);
        await Assert.That(status.GetProperty("autoLoginAttempts").GetInt32()).IsEqualTo(0);
        await Assert.That(Absent(status, "nextAutoLoginAt")).IsTrue();
        await Assert.That(status.GetProperty("lastWebhookDelivery").GetProperty("event").GetString()).IsEqualTo(SessionAlerts.LostEvent);
        await Assert.That(status.GetProperty("lastWebhookDelivery").GetProperty("delivered").GetBoolean()).IsTrue();

        // The owner logs in again.
        await LoginAsync(app, save: false);

        var recovered = await app.Webhooks.WaitForEventAsync(SessionAlerts.RecoveredEvent);
        await Assert.That(recovered.Json.GetProperty("severity").GetString()).IsEqualTo("success");
        await Assert.That(recovered.Json.GetProperty("title").GetString()).Contains(app.Vrchat.Me!.DisplayName);
        status = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.RecoveredEvent));
        await Assert.That(Absent(status, "lostAt")).IsTrue();
        await Assert.That(Absent(status, "lostReason")).IsTrue();
        await Assert.That(status.GetProperty("lastWebhookDelivery").GetProperty("event").GetString()).IsEqualTo(SessionAlerts.RecoveredEvent);
        // Once each, and a later login is no recovery.
        await LoginAsync(app, save: false);
        await app.Webhooks.AssertNoneAsync(_ => false, TimeSpan.FromSeconds(1));
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_wanted_two_factor_code_and_a_refused_password_are_reported_with_what_to_do()
    {
        foreach (var (answer, reason, words) in new[]
        {
            (WantsCode, SessionLostReason.NeedsTwoFactor, "two-factor code"),
            (RefusesPassword, SessionLostReason.PasswordRefused, "refused the saved password"),
        })
        {
            await using var app = await VrcxScenario.StartAsync();
            var accountId = await LoginAsync(app, save: true);
            await SaveWebhookAsync(app, accountId);
            var session = ExpireSession(app, answer);

            await LoseSessionAsync(app, accountId);

            var lost = await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
            await Assert.That(Field(lost, "Reason")).IsEqualTo(reason);
            await Assert.That(lost.Json.GetProperty("text").GetString()).Contains(words).And.Contains("log this account in again");
            var status = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));
            await Assert.That(status.GetProperty("lostReason").GetString()).IsEqualTo(reason);
            await Assert.That(status.GetProperty("autoLoginAttempts").GetInt32()).IsEqualTo(1);
            // Nothing more will be tried: the owner has to log in.
            await Assert.That(Absent(status, "nextAutoLoginAt")).IsTrue();
            await Assert.That(session.PasswordLogins).IsEqualTo(1);
            await Assert.That(Count(app, SessionAlerts.LostEvent)).IsEqualTo(1);
        }
    }

    [Test]
    public async Task A_failed_automatic_login_is_reported_once_with_when_the_next_is_due()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: true);
        await SaveWebhookAsync(app, accountId, format: "discord");
        Ladder(app, TimeSpan.FromHours(1));
        await using var live = await app.ConnectLiveAsync();
        ExpireSession(app, Down);

        await LoseSessionAsync(app, accountId);

        // In Discord's shape this time: one red embed.
        var lost = await app.Webhooks.WaitForAsync(r => r.Json.TryGetProperty("embeds", out _));
        var embed = lost.Json.GetProperty("embeds")[0];
        await Assert.That(embed.GetProperty("description").GetString()).Contains("could not reach VRChat").And.Contains("keeps trying");
        await Assert.That(embed.GetProperty("color").GetInt32()).IsEqualTo(0xE74C3C);
        var fields = embed.GetProperty("fields").EnumerateArray().ToDictionary(f => f.GetProperty("name").GetString()!, f => f.GetProperty("value").GetString()!);
        await Assert.That(fields["Reason"]).IsEqualTo(SessionLostReason.AutoLoginFailed);
        await Assert.That(fields.ContainsKey("Next automatic login")).IsTrue();
        var status = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));
        await Assert.That(status.GetProperty("lostReason").GetString()).IsEqualTo(SessionLostReason.AutoLoginFailed);
        await Assert.That(status.GetProperty("autoLoginAttempts").GetInt32()).IsEqualTo(1);
        var next = status.GetProperty("nextAutoLoginAt").GetDateTimeOffset();
        await Assert.That(next).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(55)).And.IsLessThan(DateTimeOffset.UtcNow.AddMinutes(65));
    }

    [Test]
    public async Task Retries_that_keep_failing_report_the_loss_once_and_the_one_that_works_reports_the_return()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: true);
        await SaveWebhookAsync(app, accountId);
        Ladder(app, TimeSpan.FromMilliseconds(50));
        var failures = 0;
        // VRChat is down for the first two password logins, then back (the original's cap is three an hour).
        ExpireSession(app, r => Interlocked.Increment(ref failures) <= 2 ? Down(r) : null);

        await LoseSessionAsync(app, accountId);

        var recovered = await app.Webhooks.WaitForEventAsync(SessionAlerts.RecoveredEvent, TimeSpan.FromSeconds(30));
        var received = app.Webhooks.Received;
        await Assert.That(received.Select(r => r.Event)).IsEquivalentTo(new[] { SessionAlerts.LostEvent, SessionAlerts.RecoveredEvent });
        await Assert.That(received[0].Event).IsEqualTo(SessionAlerts.LostEvent);
        await Assert.That(received[1]).IsEqualTo(recovered);
        var status = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.RecoveredEvent));
        await Assert.That(status.GetProperty("autoLoginAttempts").GetInt32()).IsEqualTo(0);
        await Assert.That(Absent(status, "nextAutoLoginAt")).IsTrue();
    }

    [Test]
    public async Task An_automatic_login_that_has_not_answered_is_reported_once_the_grace_is_over()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: true);
        await SaveWebhookAsync(app, accountId);
        using var vrchatAnswers = new ManualResetEventSlim();
        try
        {
            // VRChat takes the password login and says nothing.
            ExpireSession(app, _ =>
            {
                vrchatAnswers.Wait(TimeSpan.FromSeconds(60));
                return null;
            });

            await LoseSessionAsync(app, accountId);
            await app.Webhooks.AssertNoneAsync(_ => true, TimeSpan.FromSeconds(1));
            // Just short of the grace it still waits.
            app.Time.Advance(SessionAlerts.Grace - TimeSpan.FromSeconds(20));
            await app.Webhooks.AssertNoneAsync(_ => true, TimeSpan.FromSeconds(1));
            var beforeGrace = await SessionStatusAsync(app, accountId);

            app.Time.Advance(TimeSpan.FromSeconds(30));

            var lost = await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
            await Assert.That(beforeGrace.GetProperty("lostAt").ValueKind).IsEqualTo(JsonValueKind.String);
            await Assert.That(Absent(beforeGrace, "lostReason")).IsTrue();
            await Assert.That(Field(lost, "Reason")).IsEqualTo(SessionLostReason.AutoLoginPending);
            await Assert.That(lost.Json.GetProperty("text").GetString()).Contains("has not finished");
        }
        finally
        {
            vrchatAnswers.Set();
        }

        // The login answers after all: that is the return.
        await app.Webhooks.WaitForEventAsync(SessionAlerts.RecoveredEvent);
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(2);
    }

    [Test]
    public async Task A_return_is_only_reported_after_a_loss_that_was_delivered()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        NoWaits(app);
        ExpireSession(app);
        // The receiver refuses the session_lost message.
        app.Webhooks.AnswerNext(HttpStatusCode.NotFound);

        await LoseSessionAsync(app, accountId);
        await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
        var status = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));
        await LoginAsync(app, save: false);

        await Assert.That(status.GetProperty("lastWebhookDelivery").GetProperty("delivered").GetBoolean()).IsFalse();
        await Assert.That(status.GetProperty("lastWebhookDelivery").GetProperty("result").GetString()).Contains("404");
        await app.Webhooks.AssertNoneAsync(r => r.Event == SessionAlerts.RecoveredEvent, TimeSpan.FromSeconds(1));
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(1);
    }

    [Test]
    public async Task A_loss_reported_late_is_still_followed_by_its_return()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        app.Services.GetRequiredService<WebhookSender>().RetryDelays = [TimeSpan.FromSeconds(1)];
        ExpireSession(app);
        // The receiver is down for the first try, so the session_lost message arrives after the session is back.
        app.Webhooks.AnswerNext(HttpStatusCode.ServiceUnavailable);

        await LoseSessionAsync(app, accountId);
        await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
        await LoginAsync(app, save: false);

        await app.Webhooks.WaitForEventAsync(SessionAlerts.RecoveredEvent);
        await Assert.That(app.Webhooks.Received.Select(r => r.Event)).IsEquivalentTo(new[] { SessionAlerts.LostEvent, SessionAlerts.LostEvent, SessionAlerts.RecoveredEvent });
        await Assert.That(app.Webhooks.Received[2].Event).IsEqualTo(SessionAlerts.RecoveredEvent);
    }

    [Test]
    public async Task With_the_switch_off_or_no_address_nothing_is_sent()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId, enabled: false);
        ExpireSession(app);

        await LoseSessionAsync(app, accountId);
        var status = await SessionStatusAsync(app, accountId, s => !Absent(s, "lostReason"));
        await LoginAsync(app, save: false);

        await app.Webhooks.AssertNoneAsync(_ => true, TimeSpan.FromSeconds(1));
        // The status is kept all the same.
        await Assert.That(status.GetProperty("lostReason").GetString()).IsEqualTo(SessionLostReason.NoSavedPassword);
        await Assert.That(Absent(status, "lastWebhookDelivery")).IsTrue();
    }

    [Test]
    public async Task Logging_out_a_lost_account_ends_the_matter_and_a_later_login_is_not_a_return()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: false);
        await SaveWebhookAsync(app, accountId);
        ExpireSession(app);
        await LoseSessionAsync(app, accountId);
        await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
        await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));

        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync($"/1/accounts/{accountId}/session"), "logout");
        var status = await SessionStatusAsync(app, accountId);
        await LoginAsync(app, save: false);

        await Assert.That(Absent(status, "lostAt")).IsTrue();
        await Assert.That(Absent(status, "lostReason")).IsTrue();
        await app.Webhooks.AssertNoneAsync(r => r.Event == SessionAlerts.RecoveredEvent, TimeSpan.FromSeconds(1));
    }

    [Test]
    public async Task A_restart_does_not_report_the_same_loss_again_and_still_reports_the_return()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginAsync(app, save: true);
        await SaveWebhookAsync(app, accountId);
        Ladder(app, TimeSpan.FromHours(1));
        var down = true;
        var session = ExpireSession(app, r => down ? Down(r) : null);
        await LoseSessionAsync(app, accountId);
        await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
        await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));

        // The server restarts while VRChat is still down: its first try fails again.
        await app.RestartAsync();
        await app.Services.GetRequiredService<IAccountSessionManager>().ResumeAllAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (session.PasswordLogins < 2 && DateTime.UtcNow < deadline) await Task.Delay(20);
        var afterRestart = await SessionStatusAsync(app, accountId, s => s.GetProperty("autoLoginAttempts").GetInt32() >= 2);
        await app.Webhooks.AssertNoneAsync(_ => false, TimeSpan.FromSeconds(1));
        var lostReports = Count(app, SessionAlerts.LostEvent);
        // VRChat is back and the owner logs in rather than wait for the next try.
        down = false;
        await LoginAsync(app, save: true);

        await app.Webhooks.WaitForEventAsync(SessionAlerts.RecoveredEvent);
        await Assert.That(lostReports).IsEqualTo(1);
        await Assert.That(afterRestart.GetProperty("autoLoginAttempts").GetInt32()).IsGreaterThanOrEqualTo(2);
        await Assert.That(Count(app, SessionAlerts.LostEvent)).IsEqualTo(1);
        await Assert.That(Count(app, SessionAlerts.RecoveredEvent)).IsEqualTo(1);
    }

    [Test]
    public async Task The_mcp_account_list_carries_the_same_session_status()
    {
        await using var app = await VrcxScenario.StartAsync(new() { EnableMcp = true });
        var accountId = await LoginAsync(app, save: true);
        await SaveWebhookAsync(app, accountId);
        ExpireSession(app, WantsCode);
        await LoseSessionAsync(app, accountId);
        await app.Webhooks.WaitForEventAsync(SessionAlerts.LostEvent);
        var rest = await SessionStatusAsync(app, accountId, s => Sent(s, SessionAlerts.LostEvent));
        await using var mcp = await app.ConnectMcpAsync();

        var listed = JsonSerializer.SerializeToElement((await mcp.CallToolAsync("list_accounts")).StructuredContent);

        var session = listed.GetProperty("accounts").EnumerateArray().Single(a => a.GetProperty("id").GetString() == accountId).GetProperty("session");
        await Assert.That(session.GetProperty("lostReason").GetString()).IsEqualTo(SessionLostReason.NeedsTwoFactor);
        await Assert.That(session.GetProperty("lostAt").GetDateTimeOffset()).IsEqualTo(rest.GetProperty("lostAt").GetDateTimeOffset());
        await Assert.That(session.GetProperty("autoLoginAttempts").GetInt32()).IsEqualTo(1);
        await Assert.That(session.GetProperty("lastWebhookDelivery").GetProperty("event").GetString()).IsEqualTo(SessionAlerts.LostEvent);
        await Assert.That(session.GetProperty("lastWebhookDelivery").GetProperty("delivered").GetBoolean()).IsTrue();
    }
}
