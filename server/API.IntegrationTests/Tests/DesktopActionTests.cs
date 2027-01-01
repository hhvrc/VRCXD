using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using VRCX.Common.Live;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// Launching goes page to server to desktop app: the app answers over its socket and the REST call returns that.
public sealed class DesktopActionTests
{
    private const string Url = "vrchat://launch?ref=vrcx.app&id=wrld_a:1~hidden(usr_a)~region(eu)&shortName=abc-1";

    private static string AccountPath(string account, string rest) => $"/1/accounts/{account}/{rest}";

    [Test]
    public async Task A_windows_agent_can_support_ipc_while_waiting_for_the_pipe()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-pipe");
        foreach (var ready in new[] { false, true })
        {
            await pc.SendAsync(new ClientMessage { IpcListening = ready });
            await pc.PingAsync();
            var status = await app.GetJsonAsync(AccountPath("usr_nobody", "desktop"));
            var caps = status.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ToArray();
            await Assert.That(caps.Contains("ipc")).IsTrue();
            await Assert.That(caps.Contains("ipc_listening")).IsEqualTo(ready);
            await Assert.That(caps.Contains("ipc_waiting")).IsEqualTo(!ready);
        }
    }

    [Test]
    public async Task With_no_desktop_app_the_launch_is_refused()
    {
        await using var app = await VrcxScenario.StartAsync();
        var http = app.Api;

        var status = await http.GetFromJsonAsync<JsonElement>(AccountPath("usr_nobody", "desktop"));
        await Assert.That(status.GetProperty("connected").GetBoolean()).IsFalse();

        var response = await http.PostAsJsonAsync(AccountPath("usr_nobody", "game/launch"), new { url = Url, desktopMode = false, allowSecondInstance = false });
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Desktop.NotConnected");
    }

    [Test]
    public async Task Anything_but_a_launch_link_is_refused_before_it_reaches_the_app()
    {
        await using var app = await VrcxScenario.StartAsync();
        var http = app.Api;
        foreach (var bad in new[] { "https://example.test", "vrchat://launch?ref=vrcx.app&id=wrld_a:1 --evil", "vrchat://launch?ref=vrcx.app&id=a&x=\"y\"" })
        {
            var response = await http.PostAsJsonAsync(AccountPath("usr_nobody", "game/open"), new { url = bad });
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
    }

    [Test]
    public async Task The_app_of_the_account_does_the_launch_and_its_answer_comes_back()
    {
        const string account = "usr_launch_a";
        await using var app = await VrcxScenario.StartAsync();
        var http = app.Api;
        await using var pc = await app.ConnectDesktopAsync("pc-launch-a", signedInAs: account);
        await using var other = await app.ConnectDesktopAsync("pc-launch-other", signedInAs: "usr_launch_other");

        await pc.GameRunningAsync(true);
        await WaitForAsync(async () => (await http.GetFromJsonAsync<JsonElement>(AccountPath(account, "desktop"))).GetProperty("gameRunning").GetBoolean());
        var status = await http.GetFromJsonAsync<JsonElement>(AccountPath(account, "desktop"));
        await Assert.That(status.GetProperty("clientId").GetString()).IsEqualTo("pc-launch-a");

        // Refused while the game runs, then allowed once the second copy is asked for.
        var refused = http.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = true, allowSecondInstance = false });
        var first = await pc.NextActionAsync();
        await Assert.That(first.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.LaunchVrchat);
        await Assert.That(first.LaunchVrchat.LaunchUrl).IsEqualTo(Url);
        await Assert.That(first.LaunchVrchat.DesktopMode).IsTrue();
        await Assert.That(first.LaunchVrchat.AllowSecondInstance).IsFalse();
        // Only a crash relaunch keeps the crashed game's profile (upstream #645).
        await Assert.That(first.LaunchVrchat.AfterCrash).IsFalse();
        await pc.CompleteAsync(first, ActionStatus.GameRunning);
        var refusedResponse = await refused;
        await Assert.That(refusedResponse.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await refusedResponse.Content.ReadAsStringAsync()).Contains("Desktop.GameRunning");

        var allowed = http.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = false, allowSecondInstance = true });
        var second = await pc.NextActionAsync();
        await Assert.That(second.LaunchVrchat.AllowSecondInstance).IsTrue();
        await pc.CompleteAsync(second);
        await Assert.That((await allowed).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        // A failure carries the app's reason.
        var failing = http.PostAsJsonAsync(AccountPath(account, "game/open"), new { url = Url });
        var third = await pc.NextActionAsync();
        await Assert.That(third.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.OpenInstance);
        await pc.CompleteAsync(third, ActionStatus.Failed, "pipe closed");
        var failure = await failing;
        await Assert.That(failure.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        await Assert.That(await failure.Content.ReadAsStringAsync()).Contains("pipe closed");
    }

    // The profile chosen in the launch options goes with the launch as a
    // number. Left out, the PC's own launch arguments decide, so the agent is not sent one; 0 is a profile.
    [Test, Regressions.Issue(1968), Regressions.Pr(1986)]
    public async Task Issue_1968_a_launch_carries_the_chosen_profile_and_none_when_none_is_chosen()
    {
        const string account = "usr_launch_profile";
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-launch-profile", signedInAs: account);

        foreach (var profile in new int?[] { null, 0, 2, int.MaxValue })
        {
            var launching = app.Api.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = false, allowSecondInstance = false, profile });
            var action = await pc.NextActionAsync();
            await Assert.That(action.LaunchVrchat.HasProfile).IsEqualTo(profile is not null);
            await Assert.That(action.LaunchVrchat.Profile).IsEqualTo((uint)(profile ?? 0));
            await pc.CompleteAsync(action);
            await Assert.That((await launching).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        }

        foreach (var profile in new object[] { -1, 1.5, 2147483648, "1 --no-vr" })
        {
            var refused = await app.Api.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = false, allowSecondInstance = false, profile });
            await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        }
    }

    // An agent from before the profile would ignore it and start VRChat signed in to another account.
    [Test]
    public async Task An_agent_that_does_not_know_profiles_is_only_asked_for_a_launch_without_one()
    {
        const string account = "usr_launch_old";
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-launch-old", signedInAs: account, capabilities: [Capability.Launch]);

        var refused = await app.Api.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = false, allowSecondInstance = false, profile = 1 });
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("Agent.Unsupported");

        // The first action it is sent is this one, so the refused launch never reached it.
        var launching = app.Api.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = true, allowSecondInstance = false });
        var action = await pc.NextActionAsync();
        await Assert.That(action.LaunchVrchat.DesktopMode).IsTrue();
        await pc.CompleteAsync(action);
        await Assert.That((await launching).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    // The proto names the capability each action needs: an agent that does not declare it (opening
    // an instance needs the pipe, which the agent has on Windows only) is not asked at all.
    [Test]
    public async Task An_app_without_the_capability_is_not_asked_to_launch_or_open()
    {
        const string account = "usr_launch_caps";
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-launch-caps", signedInAs: account, capabilities: [Capability.Screenshots]);

        var launch = await app.Api.PostAsJsonAsync(AccountPath(account, "game/launch"), new { url = Url, desktopMode = false, allowSecondInstance = false });
        var open = await app.Api.PostAsJsonAsync(AccountPath(account, "game/open"), new { url = Url });
        await pc.PingAsync();

        foreach (var response in new[] { launch, open })
        {
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
            await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Agent.Unsupported");
        }
        await Assert.That(pc.Received.Any(m => m.MessageCase == ServerMessage.MessageOneofCase.Action
            && m.Action.ActionCase is ClientAction.ActionOneofCase.LaunchVrchat or ClientAction.ActionOneofCase.OpenInstance)).IsFalse();
    }

    [Test]
    public async Task An_app_going_away_ends_the_wait_and_clears_the_state()
    {
        const string account = "usr_launch_b";
        await using var app = await VrcxScenario.StartAsync();
        var http = app.Api;
        var pc = await app.ConnectDesktopAsync("pc-launch-b", signedInAs: account);

        var waiting = http.PostAsJsonAsync(AccountPath(account, "game/open"), new { url = Url });
        await pc.NextActionAsync();
        await pc.DisposeAsync();

        await Assert.That((await waiting).StatusCode).IsEqualTo(HttpStatusCode.GatewayTimeout);
        await WaitForAsync(async () => !(await http.GetFromJsonAsync<JsonElement>(AccountPath(account, "desktop"))).GetProperty("connected").GetBoolean());
    }

    // Joining a private instance from a link failed in the game: VRChat wants the instance's short
    // (or secure) name in the launch link, and none was sent.
    [Test, Regressions.Issue(415)]
    public async Task Issue_415_a_private_instances_launch_link_carries_vrchats_short_name()
    {
        const string location = "wrld_a:37056~private(usr_a)~region(eu)~nonce(0123ABCD)";
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.On("GET", $"instances/{location}/shortName", _ => VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(
            new System.Text.Json.Nodes.JsonObject { ["shortName"] = null, ["secureName"] = "k7pw7nu5" }));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-launch-415", signedInAs: app.AccountId);
        await pc.GameRunningAsync(true);

        var names = await app.GetJsonAsync(app.AccountPath($"instances/short-name?location={Uri.EscapeDataString(location)}"));
        var link = $"vrchat://launch?ref=vrcx.app&id={location}&shortName={names.GetProperty("secureName").GetString()}";
        var opening = app.Api.PostAsJsonAsync(app.AccountPath("game/open"), new { url = link });
        var action = await pc.NextActionAsync();
        while (action.ActionCase != ClientAction.ActionOneofCase.OpenInstance) action = await pc.NextActionAsync();
        await pc.CompleteAsync(action);

        await Assert.That(action.OpenInstance.LaunchUrl).EndsWith("~nonce(0123ABCD)&shortName=k7pw7nu5");
        await Assert.That((await opening).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        if (!await VrcxScenario.EventuallyAsync(condition, TimeSpan.FromSeconds(5))) throw new TimeoutException("condition never held");
    }
}
