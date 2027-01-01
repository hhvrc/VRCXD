using System.Text.Json;
using VRCX.Common.Live;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// What a game-log batch asks the PC to do, and only for a line that is fresh: a log read while
// catching up must not act on the PC.
public sealed class GameLogActionTests
{
    private const string Here = "wrld_action:1~region(eu)";

    // The original's quit fix: VRChat tends to hang after logging its quit, so the PC is told to
    // end it, but only for a line logged in the last three seconds.
    [Test]
    public async Task A_fresh_quit_line_asks_the_pc_to_end_vrchat_and_an_old_one_does_not()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-quit");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location(Here, "Action"));

        var old = await pc.SendLogAsync(GameLog.Quit().At(DateTimeOffset.UtcNow.AddMinutes(-1)));
        await Assert.That(old.Actions.Any(a => a.ActionCase == ClientAction.ActionOneofCase.QuitVrchat)).IsFalse();

        await pc.SendLogAsync(GameLog.Location(Here, "Action"));
        var fresh = await pc.SendLogAsync(GameLog.Quit().At(DateTimeOffset.UtcNow));
        await Assert.That(fresh.Actions.Any(a => a.ActionCase == ClientAction.ActionOneofCase.QuitVrchat)).IsTrue();
    }

    // The original's processScreenshot: the picture gets the author, the world and the players whose
    // stay in the instance is open, for a screenshot logged in the last five minutes.
    [Test, Regressions.Issue(507)]
    public async Task Issue_507_a_fresh_screenshot_gets_the_players_in_the_instance_and_an_old_one_nothing()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-shot");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location(Here, "Action"),
            GameLog.PlayerJoined("Guest", "usr_action_guest"), GameLog.PlayerJoined("Gone", "usr_action_gone"));
        await pc.SendLogAsync(GameLog.PlayerLeft("Gone", "usr_action_gone"));

        var old = await pc.SendLogAsync(GameLog.Screenshot("C:/Pictures/old.png").At(DateTimeOffset.UtcNow.AddMinutes(-10)));
        await Assert.That(old.Actions.Any(a => a.ActionCase == ClientAction.ActionOneofCase.ProcessScreenshot)).IsFalse();

        var fresh = await pc.SendLogAsync(GameLog.Screenshot("C:/Pictures/new.png"));
        var shot = fresh.Actions.Single(a => a.ActionCase == ClientAction.ActionOneofCase.ProcessScreenshot).ProcessScreenshot;
        await Assert.That(shot.Path).IsEqualTo("C:/Pictures/new.png");
        var metadata = JsonDocument.Parse(shot.MetadataJson).RootElement;
        await Assert.That(metadata.GetProperty("world").GetProperty("instanceId").GetString()).IsEqualTo(Here);
        var players = metadata.GetProperty("players").EnumerateArray().Select(p => (p.GetProperty("id").GetString(), p.GetProperty("displayName").GetString())).ToList();
        await Assert.That(players).Contains(("usr_action_guest", "Guest"));
        await Assert.That(players.Any(p => p.Item1 == "usr_action_gone")).IsFalse();
    }
}
