using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Sessions;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

/// <summary>
/// What the tests about a lost session arrange alike (SavedCredentialsTests, SessionWebhookTests):
/// a login that keeps its password, VRChat forgetting the session, and the pace of the retries.
/// </summary>
internal static class SessionSteps
{
    public const string Password = "test-saved-pass-1";

    public static object LoginBody(FakeUser me, bool save, string? primary = null) =>
        new { username = (string?)me.Json["username"] ?? "me", password = Password, saveCredentials = save, primaryPassword = primary };

    /// <summary>Logs in with <see cref="Password"/>, saved or not, and waits for the sync the login starts. Returns the account and what the login answered.</summary>
    public static async Task<(string AccountId, string Body)> LoginAndSyncAsync(VrcxScenario app, bool save)
    {
        var me = app.Vrchat.Me ?? app.Vrchat.SetMe();
        var syncs = app.Syncs.Started;
        var response = await app.Api.PostAsJsonAsync("/1/accounts/login", LoginBody(me, save));
        await VrcxScenario.EnsureSuccessAsync(response, "login");
        // The sync a login starts must be done before a test ends the session.
        await app.Syncs.WaitAsync(syncs, TimeSpan.FromSeconds(30));
        return (me.Id, await response.Content.ReadAsStringAsync());
    }

    private static string? BasicPassword(FakeRequest r)
    {
        if (r.Message.Headers.Authorization is not { Scheme: "Basic" } auth || auth.Parameter is null) return null;
        var pair = Encoding.UTF8.GetString(Convert.FromBase64String(auth.Parameter));
        return Uri.UnescapeDataString(pair[(pair.IndexOf(':') + 1)..]);
    }

    /// <summary>
    /// VRChat with the session's cookies gone: auth/user without a password answers 401 until a
    /// password login works again; what the password login answers is up to the test.
    /// </summary>
    public sealed class ExpiringSession
    {
        public bool Expired = true;
        /// <summary>The password of every password login VRChat was sent, in order. Read under its lock.</summary>
        public readonly List<string?> Passwords = [];

        public int PasswordLogins
        {
            get { lock (Passwords) return Passwords.Count; }
        }
    }

    /// <summary>Ends the session. A password login then answers what <paramref name="onPassword"/> does, and works when that is absent or answers null.</summary>
    public static ExpiringSession ExpireSession(VrcxScenario app, Func<FakeRequest, HttpResponseMessage?>? onPassword = null)
    {
        var session = new ExpiringSession();
        app.Vrchat.On("GET", "auth/user", r =>
        {
            var password = BasicPassword(r);
            if (password is null)
                return session.Expired ? FakeVrchatApi.Error(HttpStatusCode.Unauthorized, "Missing Credentials") : FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
            lock (session.Passwords) session.Passwords.Add(password);
            if (onPassword?.Invoke(r) is { } answer) return answer;
            session.Expired = false;
            return FakeVrchatApi.Ok(app.Vrchat.Me!.Json.DeepClone());
        });
        return session;
    }

    /// <summary>The account's row of GET /1/accounts.</summary>
    public static async Task<JsonElement> AccountJsonAsync(VrcxScenario app, string accountId)
    {
        var accounts = await app.GetJsonAsync("/1/accounts");
        return accounts.EnumerateArray().Single(a => a.GetProperty("userId").GetString() == accountId);
    }

    /// <summary>Whether the bytes hold the text, as UTF-8 or UTF-16: a secret stored sealed must not.</summary>
    public static bool Contains(byte[] haystack, string needle) =>
        haystack.AsSpan().IndexOf(Encoding.UTF8.GetBytes(needle)) >= 0 || haystack.AsSpan().IndexOf(Encoding.Unicode.GetBytes(needle)) >= 0;

    /// <summary>Makes the automatic login try again every <paramref name="step"/>.</summary>
    public static AccountSessionManager Ladder(VrcxScenario app, TimeSpan step)
    {
        var sessions = (AccountSessionManager)app.Services.GetRequiredService<IAccountSessionManager>();
        sessions.AutoLoginRetryLadder = [step];
        return sessions;
    }
}
