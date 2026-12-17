using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Live;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;
using static VRCX.API.IntegrationTests.Tests.SessionSteps;

namespace VRCX.API.IntegrationTests.Tests;

// The original's saved credentials, primary password and auto login (stores/auth.js,
// coordinators/authAutoLoginCoordinator.js): the password is kept encrypted, never returned, and
// used to log in again when the session expires.
public sealed class SavedCredentialsTests
{
    private const string Primary = "test-primary-1";

    private static async Task<string> LoginSavingAsync(VrcxScenario app)
    {
        var (accountId, body) = await LoginAndSyncAsync(app, save: true);
        await Assert.That(body).DoesNotContain(Password);
        return accountId;
    }

    private static List<string?> Used(ExpiringSession session)
    {
        lock (session.Passwords) return session.Passwords.Distinct().ToList();
    }

    [Test]
    public async Task Saving_credentials_stores_the_password_encrypted_and_never_returns_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);

        await using (var db = app.CreateDbContext())
        {
            var saved = await db.SavedCredentials.AsNoTracking().SingleAsync(c => c.AccountId == accountId);
            await Assert.That(saved.Protection).IsEqualTo(CredentialProtection.DataProtection);
            await Assert.That(Contains(saved.Secret, Password)).IsFalse();
            var account = await db.Accounts.AsNoTracking().SingleAsync(a => a.UserId == accountId);
            await Assert.That(JsonSerializer.Serialize(account.Cookies)).DoesNotContain(Password);
            await Assert.That(JsonSerializer.Serialize(account.Settings)).DoesNotContain(Password);
        }
        var listed = await app.Api.GetStringAsync("/1/accounts");
        await Assert.That(listed).DoesNotContain(Password);
        var json = await AccountJsonAsync(app, accountId);
        await Assert.That(json.GetProperty("hasSavedCredentials").GetBoolean()).IsTrue();
        await Assert.That(json.GetProperty("savedCredentialsNeedPrimaryPassword").GetBoolean()).IsFalse();
        await Assert.That(app.Logs.All.Any(l => l.ToString().Contains(Password, StringComparison.Ordinal))).IsFalse();

        // It still opens: the server can use it by itself.
        var store = app.Services.GetRequiredService<SavedCredentialStore>();
        await Assert.That(store.Open((await store.FindAsync(accountId, CancellationToken.None))!, null)).IsEqualTo(Password);
    }

    // Punctuation in a valid password appeared to cause a 401 during login.
    [Test, Regressions.Issue(655)]
    public async Task Issue_655_punctuation_in_the_password_is_escaped_once_for_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        string? credentials = null;
        ExpireSession(app, request =>
        {
            credentials = request.Message.Headers.Authorization!.Parameter;
            return null;
        });
        var response = await app.Api.PostAsJsonAsync("/1/accounts/login", new { username = "tester", password = "@synthetic&pass" });
        await VrcxScenario.EnsureSuccessAsync(response, "login");
        await Assert.That(credentials).IsEqualTo(Convert.ToBase64String("tester:%40synthetic%26pass"u8));
    }

    [Test]
    public async Task Without_save_credentials_no_password_is_kept()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(me, false)), "login");

        await using var db = app.CreateDbContext();
        await Assert.That(await db.SavedCredentials.AnyAsync()).IsFalse();
        await Assert.That((await AccountJsonAsync(app, me.Id)).GetProperty("hasSavedCredentials").GetBoolean()).IsFalse();
    }

    // The code must finish login even after the browser clears the password field.
    [Test, Regressions.Issue(923)]
    public async Task Issue_923_two_factor_login_saves_the_password_once_the_code_verifies()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        app.Vrchat.TwoFactorCode = "123456";
        var first = await (await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(me, true))).Content.ReadFromJsonAsync<JsonElement>();
        await using (var db = app.CreateDbContext())
            await Assert.That(await db.SavedCredentials.AnyAsync()).IsFalse();

        var verified = await app.Api.PostAsJsonAsync("/1/accounts/login/2fa", new { pendingId = first.GetProperty("pendingId").GetString(), method = "totp", code = "123456" });
        await VrcxScenario.EnsureSuccessAsync(verified, "2fa");

        await using (var db = app.CreateDbContext())
            await Assert.That(await db.SavedCredentials.AnyAsync(c => c.AccountId == me.Id)).IsTrue();
    }

    // A change of network could invalidate the session and leave the account signed out.
    [Test, Regressions.Issue(40), Regressions.Issue(117)]
    public async Task Issue_40_an_expired_session_logs_in_again_with_the_saved_password()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await using var live = await app.ConnectLiveAsync();
        var session = ExpireSession(app);

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");

        var attempting = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "attempting");
        await Assert.That(attempting.AutoLoginDelay).IsEqualTo(0u);
        var success = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "success");
        await Assert.That(success.SessionValid).IsTrue();
        await Assert.That(success.AccountId).IsEqualTo(accountId);
        await Assert.That(Used(session)).IsEquivalentTo(new List<string?> { Password });
        await using var db = app.CreateDbContext();
        await Assert.That((await db.Accounts.AsNoTracking().SingleAsync(a => a.UserId == accountId)).SessionValid).IsTrue();
        await Assert.That(app.Services.GetRequiredService<IAccountSessionManager>().Get(accountId)).IsNotNull();
        await Assert.That(app.Logs.All.Any(l => l.ToString().Contains(Password, StringComparison.Ordinal))).IsFalse();
    }

    [Test]
    public async Task The_auto_login_delay_setting_goes_with_the_attempt()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        var settings = await app.GetJsonAsync($"/1/accounts/{accountId}/settings");
        var patched = JsonNode.Parse(settings.GetRawText())!.AsObject();
        patched["autoLoginDelayEnabled"] = true;
        patched["autoLoginDelaySeconds"] = 25;
        var stored = await (await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/settings", patched)).Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(stored.GetProperty("autoLoginDelaySeconds").GetInt32()).IsEqualTo(10);
        patched["autoLoginDelaySeconds"] = 3;
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync($"/1/accounts/{accountId}/settings", patched), "settings");
        await using var live = await app.ConnectLiveAsync();
        ExpireSession(app);

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");

        var attempting = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "attempting");
        await Assert.That(attempting.AutoLoginDelay).IsEqualTo(3u);
        await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "success");
    }

    [Test]
    public async Task A_refused_saved_password_is_removed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await using var live = await app.ConnectLiveAsync();
        ExpireSession(app, _ => FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Invalid Username/Email or Password"));

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");

        var invalid = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "invalid");
        await Assert.That(invalid.SessionValid).IsFalse();
        await using var db = app.CreateDbContext();
        await Assert.That(await db.SavedCredentials.AnyAsync(c => c.AccountId == accountId)).IsFalse();
        await Assert.That((await db.Accounts.AsNoTracking().SingleAsync(a => a.UserId == accountId)).SessionValid).IsFalse();
    }

    [Test]
    public async Task Two_factor_still_needs_the_user()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await using var live = await app.ConnectLiveAsync();
        ExpireSession(app, _ => FakeVrchatApi.Ok(new JsonObject { ["requiresTwoFactorAuth"] = new JsonArray("totp", "otp") }));

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");

        var failed = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "failed");
        await Assert.That(failed.SessionValid).IsFalse();
        await using var db = app.CreateDbContext();
        // The password is fine: it stays for the user's own login with the code.
        await Assert.That(await db.SavedCredentials.AnyAsync(c => c.AccountId == accountId)).IsTrue();
        await Assert.That((await db.Accounts.AsNoTracking().SingleAsync(a => a.UserId == accountId)).SessionValid).IsFalse();

        var relogin = await (await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { })).Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(relogin.GetProperty("status").GetString()).IsEqualTo("needsTwoFactor");
    }

    private static AccountSessionManager QuickRetries(VrcxScenario app) => Ladder(app, TimeSpan.FromMilliseconds(50));

    [Test]
    public async Task A_login_VRChat_could_not_answer_is_tried_again_until_it_works()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        QuickRetries(app);
        await using var live = await app.ConnectLiveAsync();
        // VRChat is down for the first two password logins, then back.
        var failures = 0;
        ExpiringSession? session = null;
        session = ExpireSession(app, _ =>
        {
            if (Interlocked.Increment(ref failures) <= 2) return FakeVrchatApi.Error(HttpStatusCode.ServiceUnavailable, "down");
            session!.Expired = false;
            return FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
        });

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");

        await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "failed");
        var success = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "success");
        await Assert.That(success.SessionValid).IsTrue();
        await Assert.That(failures).IsEqualTo(3);
        await using var db = app.CreateDbContext();
        await Assert.That(await db.SavedCredentials.AnyAsync(c => c.AccountId == accountId)).IsTrue();
    }

    [Test]
    public async Task A_refused_password_and_a_wanted_code_are_not_tried_again()
    {
        foreach (var answer in new Func<FakeRequest, HttpResponseMessage>[]
        {
            _ => FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Invalid Username/Email or Password"),
            _ => FakeVrchatApi.Ok(new JsonObject { ["requiresTwoFactorAuth"] = new JsonArray("totp", "otp") }),
        })
        {
            await using var app = await VrcxScenario.StartAsync();
            var accountId = await LoginSavingAsync(app);
            QuickRetries(app);
            await using var live = await app.ConnectLiveAsync();
            var logins = 0;
            ExpireSession(app, r =>
            {
                Interlocked.Increment(ref logins);
                return answer(r);
            });

            await app.Api.GetAsync($"/1/accounts/{accountId}/profile");
            await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin is "invalid" or "failed");
            await Task.Delay(TimeSpan.FromMilliseconds(500));

            await Assert.That(logins).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Logging_out_ends_the_retries()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        var sessions = QuickRetries(app);
        sessions.AutoLoginRetryLadder = [TimeSpan.FromMilliseconds(300)];
        await using var live = await app.ConnectLiveAsync();
        var logins = 0;
        ExpireSession(app, _ =>
        {
            Interlocked.Increment(ref logins);
            return FakeVrchatApi.Error(HttpStatusCode.ServiceUnavailable, "down");
        });

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");
        await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "failed");
        await sessions.LogoutAsync(accountId, CancellationToken.None);
        var after = logins;
        await Task.Delay(TimeSpan.FromSeconds(1));

        await Assert.That(logins).IsEqualTo(after);
    }

    // A restart should not mean entering saved credentials again.
    [Test, Regressions.Issue(1040)]
    public async Task Issue_1040_a_session_lost_before_a_restart_is_still_logged_in_again_after_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        var down = true;
        ExpiringSession? session = null;
        session = ExpireSession(app, _ =>
        {
            if (down) return FakeVrchatApi.Error(HttpStatusCode.ServiceUnavailable, "down");
            session!.Expired = false;
            return FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
        });
        await using (var live = await app.ConnectLiveAsync())
        {
            await app.Api.GetAsync($"/1/accounts/{accountId}/profile");
            await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "failed");
        }

        // VRChat is back by the time the server is: its start is what tries again.
        down = false;
        await app.RestartAsync();
        var sessions = app.Services.GetRequiredService<IAccountSessionManager>();
        await sessions.ResumeAllAsync(CancellationToken.None);

        await VrcxScenario.EventuallyAsync(() => sessions.Get(accountId) is not null, TimeSpan.FromSeconds(20));
        await Assert.That(sessions.Get(accountId)).IsNotNull();
    }

    [Test]
    public async Task Auto_login_stops_after_three_attempts_within_an_hour()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        ExpireSession(app, _ => FakeVrchatApi.Error(HttpStatusCode.BadRequest, "nope"));
        var sessions = app.Services.GetRequiredService<IAccountSessionManager>();

        var outcomes = new List<AutoLoginOutcome>();
        for (var i = 0; i < 4; i++) outcomes.Add(await sessions.AutoLoginAsync(accountId, CancellationToken.None));
        app.Time.Advance(TimeSpan.FromMinutes(61));
        outcomes.Add(await sessions.AutoLoginAsync(accountId, CancellationToken.None));

        await Assert.That(outcomes).IsEquivalentTo(new List<AutoLoginOutcome>
        {
            AutoLoginOutcome.Failed, AutoLoginOutcome.Failed, AutoLoginOutcome.Failed, AutoLoginOutcome.TooManyAttempts, AutoLoginOutcome.Failed,
        });
    }

    // Users had to type the login in again although they had saved it: a saved account logs in with
    // one click.
    [Test, Regressions.Issue(156)]
    public async Task Issue_156_clicking_a_saved_account_logs_in_with_its_password()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync($"/1/accounts/{accountId}/session"), "logout");
        await Assert.That((await AccountJsonAsync(app, accountId)).GetProperty("hasSavedCredentials").GetBoolean()).IsTrue();
        var session = ExpireSession(app);

        var response = await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { });
        await VrcxScenario.EnsureSuccessAsync(response, "relogin");

        await Assert.That((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString()).IsEqualTo("loggedIn");
        await Assert.That(Used(session)).IsEquivalentTo(new List<string?> { Password });
        await Assert.That((await AccountJsonAsync(app, accountId)).GetProperty("sessionValid").GetBoolean()).IsTrue();
    }

    [Test]
    public async Task A_saved_account_click_vrchat_refuses_removes_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        ExpireSession(app, _ => FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Invalid Username/Email or Password"));

        var response = await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { });

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("SavedLogin.Invalid");
        await Assert.That((await AccountJsonAsync(app, accountId)).GetProperty("hasSavedCredentials").GetBoolean()).IsFalse();
    }

    // Saved logins needed a second password before they could be used.
    [Test, Regressions.Issue(219), Regressions.Pr(226)]
    public async Task Issue_219_the_primary_password_encrypts_saved_passwords_and_is_asked_for()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);

        var on = await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = Primary });
        await VrcxScenario.EnsureSuccessAsync(on, "primary on");
        await Assert.That((await app.GetJsonAsync("/1/accounts/primary-password")).GetProperty("enabled").GetBoolean()).IsTrue();
        await using (var db = app.CreateDbContext())
        {
            var saved = await db.SavedCredentials.AsNoTracking().SingleAsync(c => c.AccountId == accountId);
            await Assert.That(saved.Protection).IsEqualTo(CredentialProtection.PrimaryPassword);
            await Assert.That(Contains(saved.Secret, Password)).IsFalse();
            await Assert.That(Contains(saved.Secret, Primary)).IsFalse();
            var settingsText = string.Join("\n", await db.ServerSettings.AsNoTracking().Select(s => s.Key + "=" + s.Value).ToListAsync());
            await Assert.That(settingsText).DoesNotContain(Primary);
        }
        await Assert.That((await AccountJsonAsync(app, accountId)).GetProperty("savedCredentialsNeedPrimaryPassword").GetBoolean()).IsTrue();

        // The server cannot use it by itself any more.
        var sessions = app.Services.GetRequiredService<IAccountSessionManager>();
        await Assert.That(await sessions.AutoLoginAsync(accountId, CancellationToken.None)).IsEqualTo(AutoLoginOutcome.PrimaryPassword);

        ExpireSession(app);
        var missing = await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { });
        await Assert.That((await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("SavedLogin.PrimaryPasswordRequired");
        var wrong = await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { primaryPassword = "test-wrong-1" });
        await Assert.That(wrong.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await wrong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("SavedLogin.IncorrectPrimaryPassword");
        var right = await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { primaryPassword = Primary });
        await VrcxScenario.EnsureSuccessAsync(right, "relogin with primary");

        // Off needs it; a wrong one changes nothing.
        var offWrong = await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = false, password = "test-wrong-1" });
        await Assert.That(offWrong.StatusCode).IsEqualTo(HttpStatusCode.Forbidden);
        await Assert.That((await app.GetJsonAsync("/1/accounts/primary-password")).GetProperty("enabled").GetBoolean()).IsTrue();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = false, password = Primary }), "primary off");
        await using (var db = app.CreateDbContext())
            await Assert.That((await db.SavedCredentials.AsNoTracking().SingleAsync(c => c.AccountId == accountId)).Protection).IsEqualTo(CredentialProtection.DataProtection);
        await Assert.That(app.Logs.All.Any(l => l.ToString().Contains(Primary, StringComparison.Ordinal) || l.ToString().Contains(Password, StringComparison.Ordinal))).IsFalse();
    }

    // The original's prompt takes 1 to 32 characters, and so does the client's; the server holds the
    // same limit, so nothing can set a primary password the prompt could not type.
    [Test]
    public async Task A_primary_password_longer_than_32_characters_is_refused()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        var tooLong = await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = new string('p', 33) });
        var empty = await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = "" });

        await Assert.That(tooLong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(empty.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That((await app.GetJsonAsync("/1/accounts/primary-password")).GetProperty("enabled").GetBoolean()).IsFalse();
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = new string('p', 32) }), "32 characters");
    }

    // A new login must keep the same protection as the ones already saved.
    [Test, Regressions.Pr(227)]
    public async Task Pr_227_saving_while_the_primary_password_is_on_needs_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = Primary }), "primary on");
        var me = app.Vrchat.Me!;

        var missing = await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(me, true));
        await Assert.That((await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("SavedLogin.PrimaryPasswordRequired");
        var wrong = await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(me, true, "test-wrong-1"));
        await Assert.That((await wrong.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString()).IsEqualTo("SavedLogin.IncorrectPrimaryPassword");
        var right = await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(me, true, Primary));
        await VrcxScenario.EnsureSuccessAsync(right, "login with primary");

        var store = app.Services.GetRequiredService<SavedCredentialStore>();
        var saved = (await store.FindAsync(accountId, CancellationToken.None))!;
        await Assert.That(saved.Protection).IsEqualTo(CredentialProtection.PrimaryPassword);
        await Assert.That(store.Open(saved, Primary)).IsEqualTo(Password);
    }

    [Test]
    public async Task Removing_the_last_saved_login_turns_the_primary_password_off()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = Primary }), "primary on");

        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync($"/1/accounts/{accountId}/saved-login"), "remove");

        var account = await AccountJsonAsync(app, accountId);
        await Assert.That(account.GetProperty("hasSavedCredentials").GetBoolean()).IsFalse();
        await Assert.That(account.GetProperty("sessionValid").GetBoolean()).IsFalse();
        await Assert.That((await app.GetJsonAsync("/1/accounts/primary-password")).GetProperty("enabled").GetBoolean()).IsFalse();
    }

    // A primary password with characters of several bytes, shorter than 32 characters but longer
    // than 32 bytes, broke the encryption of the saved password.
    [Test, Regressions.Pr(1596)]
    [Arguments("ひみつのあいことばはながいのです")]
    [Arguments("éééééééééééééééééééééééééééééééé")]
    public async Task Pr_1596_a_primary_password_of_multi_byte_characters_protects_and_opens_a_saved_login(string primary)
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);

        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = primary }), "primary on");
        var session = ExpireSession(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { primaryPassword = primary }), "relogin");

        await Assert.That(Used(session)).IsEquivalentTo(new List<string?> { Password });
    }

    // After the internet dropped for a while, logging in no longer worked. Once the network is back
    // the saved account is logged in again, with nobody doing anything.
    [Test, Regressions.Issue(1662), Regressions.Issue(126)]
    public async Task Issue_1662_after_the_network_drops_the_account_logs_in_again_by_itself()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        QuickRetries(app);
        await using var live = await app.ConnectLiveAsync();
        var drops = 0;
        ExpiringSession? session = null;
        session = ExpireSession(app, _ =>
        {
            if (Interlocked.Increment(ref drops) <= 2) throw new HttpRequestException("the network is unreachable");
            session!.Expired = false;
            return FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
        });

        await app.Api.GetAsync($"/1/accounts/{accountId}/profile");

        await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "failed");
        var success = await live.WaitForAsync<AccountSessionChanged>(e => e.AutoLogin == "success");
        await Assert.That(success.SessionValid).IsTrue();
        await Assert.That(app.Services.GetRequiredService<IAccountSessionManager>().Get(accountId)).IsNotNull();
    }

    // After a saved login was refused (the VRChat password had changed) the primary password stayed
    // half set up: nothing asked for it again and the setting could not be turned on.
    [Test, Regressions.Issue(1592)]
    public async Task Issue_1592_the_primary_password_can_be_set_again_after_a_refused_saved_login()
    {
        await using var app = await VrcxScenario.StartAsync();
        var accountId = await LoginSavingAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = Primary }), "primary on");
        var refuse = true;
        ExpireSession(app, _ => refuse ? FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Invalid Username/Email or Password") : null);
        var relogin = await app.Api.PostAsJsonAsync($"/1/accounts/{accountId}/relogin", new { primaryPassword = Primary });
        await Assert.That(relogin.StatusCode).IsEqualTo(HttpStatusCode.Unauthorized);
        await Assert.That((await app.GetJsonAsync("/1/accounts/primary-password")).GetProperty("enabled").GetBoolean()).IsFalse();

        refuse = false;
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(app.Vrchat.Me!, true)), "login again");
        var on = await app.Api.PutAsJsonAsync("/1/accounts/primary-password", new { enabled = true, password = Primary });

        await VrcxScenario.EnsureSuccessAsync(on, "primary on again");
        var account = await AccountJsonAsync(app, accountId);
        await Assert.That(account.GetProperty("savedCredentialsNeedPrimaryPassword").GetBoolean()).IsTrue();
    }
}
