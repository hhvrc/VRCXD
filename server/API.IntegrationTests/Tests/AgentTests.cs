using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using VRCX.Common.Live;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// The agent says what it does in its hello; the desktop status passes that on with SteamVR and the
// PC's folders, so pages offer only what the PC can do.
public sealed class AgentStatusTests
{
    [Test]
    public async Task The_desktop_topic_tracks_the_selected_pc_and_drops_its_controls_after_disconnect()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var live = await app.ConnectLiveAsync();
        var start = await live.SubscribeSnapshotAsync(1, "desktop", app.AccountId);
        await Assert.That(start.Desktop.Connected).IsFalse();
        await using (var pc = await app.ConnectDesktopAsync("pc-topic", capabilities: [Capability.Ipc, Capability.Launch]))
        {
            var attached = await live.DeltaAsync(1, d => d.Desktop.Connected);
            var rest = await app.GetJsonAsync(app.AccountPath("desktop"));
            await Assert.That(attached.Desktop.ClientId).IsEqualTo(rest.GetProperty("clientId").GetString());
            await Assert.That(attached.Desktop.Folders.Photos).IsEqualTo(rest.GetProperty("folders").GetProperty("photos").GetString());
            await pc.SendAsync(new ClientMessage { IpcListening = true });
            await pc.GameStateAsync(true, steamVrRunning: true, launchArguments: "--no-vr");
            var running = await live.DeltaAsync(1, d => d.Desktop.GameRunning);
            await Assert.That(running.Desktop.Capabilities).Contains("ipc_listening");
            await Assert.That(running.Desktop.LastLaunchArguments).IsEqualTo("--no-vr");
            await Assert.That(running.Desktop.GameNoVr && running.Desktop.SteamVrRunning).IsTrue();
            await Assert.That(running.Desktop.HasGameStartedAt).IsTrue();
            await pc.GameStateAsync(false);
            var stopped = await live.DeltaAsync(1, d => d.Rev > running.Rev && !d.Desktop.GameRunning);
            await Assert.That(stopped.Desktop.HasLastGameStoppedAt).IsTrue();
            await Assert.That(stopped.Desktop.HasGameStartedAt).IsFalse();
        }
        var gone = await live.DeltaAsync(1, d => !d.Desktop.Connected);
        await Assert.That(gone.Desktop.Capabilities).IsEmpty();
        await Assert.That(gone.Desktop.Folders).IsNull();
        await Assert.That(gone.Desktop.HasLastGameStoppedAt).IsTrue();
    }

    [Test]
    public async Task The_desktop_topic_follows_account_reassignment_and_ignores_another_accounts_game()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-owner");
        await using var live = await app.ConnectLiveAsync();
        var initial = await live.SubscribeSnapshotAsync(1, "desktop", app.AccountId);
        await Assert.That(initial.Desktop.ClientId).IsEqualTo("pc-owner");
        await pc.SendLogAsync(GameLog.UserAuthenticated("usr_other", "Other"));
        var changed = await live.DeltaAsync(1, d => !d.Desktop.Connected);
        await Assert.That(changed.Desktop.HasClientId).IsFalse();
        await pc.GameStateAsync(true, launchArguments: "--profile=3");
        await live.AssertNoDeltaAsync(1, TimeSpan.FromMilliseconds(600));
        await live.UnsubscribeAsync(1);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await using var again = await app.ConnectLiveAsync();
        var restored = await again.SubscribeSnapshotAsync(2, "desktop", app.AccountId);
        await Assert.That(restored.Desktop.LastLaunchArguments).IsEqualTo("--profile=3");
    }

    [Test]
    public async Task The_status_carries_the_agents_capabilities_folders_and_SteamVR()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-caps", capabilities: [Capability.Launch, Capability.OpenInstance, Capability.Folders]);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await pc.GameStateAsync(running: true, steamVrRunning: true);

        var status = await app.GetJsonAsync(app.AccountPath("desktop"));
        await Assert.That(status.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!).ToList()).IsEquivalentTo(["launch", "open_instance", "folders"]);
        await Assert.That(status.GetProperty("os").GetString()).IsEqualTo("windows");
        await Assert.That(status.GetProperty("steamVrRunning").GetBoolean()).IsTrue();
        await Assert.That(status.GetProperty("folders").GetProperty("photos").GetString()).IsEqualTo(FakeDesktop.TestFolders.Photos);

        await pc.GameStateAsync(running: true, steamVrRunning: false);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("steamVrRunning").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task The_game_instance_is_where_the_game_log_has_the_game_and_empty_without_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var none = await app.GetJsonAsync(app.AccountPath("game/instance"));
        await Assert.That(none.TryGetProperty("location", out var noLocation) && noLocation.ValueKind != System.Text.Json.JsonValueKind.Null).IsFalse();

        await using var pc = await app.ConnectDesktopAsync("pc-game-instance");
        const string here = "wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b:1";
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location(here, "Club"));

        var inInstance = await app.GetJsonAsync(app.AccountPath("game/instance"));
        await Assert.That(inInstance.GetProperty("location").GetString()).IsEqualTo(here);
    }

    // The original's GetVRChatLaunchArguments, which its launch options show as "Last VRChat Launch
    // Arguments": what the running or last game was started with, as the agent read it from the process.
    [Test]
    public async Task The_status_carries_what_VRChat_was_last_started_with()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("lastLaunchArguments").GetString()).IsEqualTo("");

        await using var pc = await app.ConnectDesktopAsync("pc-args");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await pc.GameStateAsync(running: true);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("lastLaunchArguments").GetString()).IsEqualTo("");

        await pc.GameStateAsync(running: true, launchArguments: "--fps=90 --profile=2");
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("lastLaunchArguments").GetString()).IsEqualTo("--fps=90 --profile=2");

        // Still what it was started with once it closed.
        await pc.GameStateAsync(running: false, closedGracefully: true, launchArguments: "--fps=90 --profile=2");
        var stopped = await app.GetJsonAsync(app.AccountPath("desktop"));
        await Assert.That(stopped.GetProperty("gameRunning").GetBoolean()).IsFalse();
        await Assert.That(stopped.GetProperty("lastLaunchArguments").GetString()).IsEqualTo("--fps=90 --profile=2");
    }

    // The original's OnProcessStateChanged: a running VRChat started with --no-vr is in desktop mode even
    // when its log's "VR Disabled" line was never read (VRCX, here the agent, started after it).
    [Test]
    public async Task A_running_game_started_with_no_vr_is_in_desktop_mode_without_its_log_line()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-novr-args");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        await pc.GameStateAsync(running: true, launchArguments: "--fps=90");
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("gameNoVr").GetBoolean()).IsFalse();

        await pc.GameStateAsync(running: true, launchArguments: "--fps=90 --no-vr");
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("gameNoVr").GetBoolean()).IsTrue();

        // A state without the argument says nothing about the mode: the log's lines still decide.
        await pc.GameStateAsync(running: false, closedGracefully: true, launchArguments: "--fps=90 --no-vr");
        await pc.GameStateAsync(running: true, launchArguments: "--fps=90");
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("gameNoVr").GetBoolean()).IsTrue();
        await pc.SendLogAsync(GameLog.OpenVrInit());
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("gameNoVr").GetBoolean()).IsFalse();
    }

    [Test]
    public async Task An_action_the_agent_did_not_declare_is_refused_before_it_is_sent()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-nocaps", capabilities: [Capability.Launch]);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var response = await app.Api.PostAsJsonAsync(app.AccountPath("agent/open-folder"), new { folder = "photos" });
        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await response.Content.ReadAsStringAsync()).Contains("Agent.Unsupported");
    }

    [Test]
    public async Task Photo_browsing_relays_the_cursor_and_file_version_to_the_accounts_agent()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-photos");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        var path = app.AccountPath("agent/photos");
        var list = app.Api.PostAsJsonAsync(path, new { after = "old.png", metadataOnly = true });
        var action = await pc.NextActionAsync();
        await Assert.That(action.ReadPhotos.After).IsEqualTo("old.png");
        await Assert.That(action.ReadPhotos.MetadataOnly).IsTrue();
        await pc.CompleteAsync(action, json: """{"files":[],"more":false}""");
        await Assert.That((await list).StatusCode).IsEqualTo(HttpStatusCode.OK);
        var read = app.Api.PostAsJsonAsync(path, new { relativePath = "new.png", offset = 4096, modifiedMs = 42 });
        action = await pc.NextActionAsync();
        await Assert.That((action.ReadPhotos.RelativePath, action.ReadPhotos.Offset, action.ReadPhotos.ModifiedMs)).IsEqualTo(("new.png", 4096ul, 42ul));
        await pc.CompleteAsync(action, ActionStatus.NotFound, "Photo changed");
        await Assert.That((await read).StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task Relayed_actions_answer_with_what_the_agent_said()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-folders");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var open = app.Api.PostAsJsonAsync(app.AccountPath("agent/open-folder"), new { folder = "ugc_photos", relativePath = "Prints/a.png" });
        var action = await pc.NextActionAsync();
        await Assert.That(action.OpenFolder.Folder).IsEqualTo(Folder.UgcPhotos);
        await Assert.That(action.OpenFolder.RelativePath).IsEqualTo("Prints/a.png");
        await pc.CompleteAsync(action, ActionStatus.NotFound, "That file is not in the folder");
        await Assert.That((await open).StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var pick = app.Api.PostAsJsonAsync(app.AccountPath("agent/pick-path"), new { purpose = "ugc_folder" });
        action = await pc.NextActionAsync();
        await Assert.That(action.PickPath.Purpose).IsEqualTo(PickPurpose.UgcFolder);
        await pc.CompleteAsync(action, json: """{"path":"D:/Prints"}""");
        var picked = await pick;
        await Assert.That(picked.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await Assert.That((await picked.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("path").GetString()).IsEqualTo("D:/Prints");

        var bad = await app.Api.PostAsJsonAsync(app.AccountPath("agent/open-folder"), new { folder = "windows" });
        await Assert.That(bad.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }
}

// The settings the agent acts on by itself reach it on connect and on every save.
public sealed class AgentSettingsPushTests
{
    [Test]
    public async Task Saved_settings_reach_the_pc_and_a_reconnect_gets_them_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var pc = await app.ConnectDesktopAsync("pc-settings");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var settings = await app.GetJsonAsync(app.AccountPath("settings"));
        var body = System.Text.Json.Nodes.JsonNode.Parse(settings.GetRawText())!.AsObject();
        body["ugcFolderPath"] = " D:/Prints ";
        body["enableAppLauncher"] = false;
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("settings"), body), "save settings");

        var pushed = await pc.NextAgentSettingsAsync();
        await Assert.That(pushed.UgcFolder).IsEqualTo("D:/Prints");
        await Assert.That(pushed.AppLauncherEnabled).IsFalse();
        await Assert.That(pushed.AppLauncherKillOnExit).IsTrue();

        await pc.DisposeAsync();
        await using var again = await app.ConnectDesktopAsync("pc-settings");
        await Assert.That((await again.NextAgentSettingsAsync()).UgcFolder).IsEqualTo("D:/Prints");
    }

    [Test]
    public async Task The_settings_of_an_account_this_server_does_not_have_are_a_404()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var settings = await app.GetJsonAsync(app.AccountPath("settings"));

        var read = await app.Api.GetAsync("/1/accounts/usr_nobody/settings");
        var saved = await app.Api.PutAsync("/1/accounts/usr_nobody/settings", new StringContent(settings.GetRawText(), System.Text.Encoding.UTF8, "application/json"));

        await Assert.That(read.StatusCode).IsEqualTo(System.Net.HttpStatusCode.NotFound);
        await Assert.That(saved.StatusCode).IsEqualTo(System.Net.HttpStatusCode.NotFound);
        await Assert.That((await saved.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("type").GetString()).IsEqualTo("Account.NotFound");
    }

    [Test]
    public async Task OpenVR_settings_reach_the_pc_and_its_hmd_afk_reaches_the_status()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-vr");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var settings = await app.GetJsonAsync(app.AccountPath("settings"));
        var body = System.Text.Json.Nodes.JsonNode.Parse(settings.GetRawText())!.AsObject();
        body["openVr"] = true;
        body["openVrAlways"] = true;
        body["overlayWrist"] = true;
        body["overlayButton"] = true;
        body["overlayHand"] = 2;
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("settings"), body), "save settings");
        var pushed = await pc.NextAgentSettingsAsync();
        await Assert.That((pushed.OpenVr, pushed.OpenVrAlways, pushed.WristOverlay, pushed.OverlayMenuButton, pushed.OverlayHand)).IsEqualTo((true, true, true, true, 2u));

        await pc.HmdAfkAsync(true);
        var status = await app.GetJsonAsync(app.AccountPath("desktop"));
        await Assert.That(status.GetProperty("hmdAfk").GetBoolean()).IsTrue();
    }

    // The original's "Disable GameLog": the agent stops reading the log, so it is told.
    [Test, Regressions.Issue(332)]
    public async Task Issue_332_turning_the_game_log_off_reaches_the_pc_and_a_reconnect_gets_it_again()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var pc = await app.ConnectDesktopAsync("pc-gamelog-off");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        var body = System.Text.Json.Nodes.JsonNode.Parse((await app.GetJsonAsync(app.AccountPath("settings"))).GetRawText())!.AsObject();
        await Assert.That(AgentSettingsPush.For(new AccountSettings()).ApplyAgentSettings.GameLogDisabled).IsFalse();

        body["gameLogDisabled"] = true;
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("settings"), body), "save settings");
        await Assert.That((await pc.NextAgentSettingsAsync()).GameLogDisabled).IsTrue();

        await pc.DisposeAsync();
        await using var again = await app.ConnectDesktopAsync("pc-gamelog-off");
        await Assert.That((await again.NextAgentSettingsAsync()).GameLogDisabled).IsTrue();
    }

    [Test]
    public async Task An_agent_without_the_settings_capability_is_not_sent_them()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-old", capabilities: [Capability.Launch]);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        var settings = await app.GetJsonAsync(app.AccountPath("settings"));
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsync(app.AccountPath("settings"), new StringContent(settings.GetRawText(), System.Text.Encoding.UTF8, "application/json")), "save settings");
        await Assert.That(async () => await pc.NextAgentSettingsAsync(TimeSpan.FromSeconds(1))).Throws<TimeoutException>();
    }

    [Test]
    public async Task Deleting_all_screenshot_metadata_is_relayed_with_the_confirmation()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-meta");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var delete = app.Api.PostAsJsonAsync(app.AccountPath("agent/screenshot-metadata/delete-all"), new { confirm = true });
        var action = await pc.NextActionAsync();
        await Assert.That(action.DeleteScreenshotMetadata.All).IsTrue();
        await Assert.That(action.DeleteScreenshotMetadata.Confirm).IsTrue();
        await pc.CompleteAsync(action, json: """{"changed":3}""");
        await Assert.That((await (await delete).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("changed").GetInt32()).IsEqualTo(3);

        var refused = app.Api.PostAsJsonAsync(app.AccountPath("agent/screenshot-metadata/delete-all"), new { confirm = false });
        await pc.CompleteAsync(await pc.NextActionAsync(), ActionStatus.NotConfirmed, "Not confirmed");
        await Assert.That((await refused).StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }
}

// The original's runCheckIfGameCrashedFlow: VRChat closing without its quit line starts it again in
// the instance it was in, when the account asked for that.
public sealed class CrashRelaunchTests
{
    private const string Here = "wrld_crash:1~region(eu)";

    private static async Task<(VrcxScenario App, FakeDesktop Pc)> PlayingAsync(string clientId, bool relaunch, params LogEntry[] extra)
    {
        var app = await VrcxScenario.StartAsync();
        var relauncher = app.Services.GetRequiredService<CrashRelaunch>();
        relauncher.VrDelay = relauncher.DesktopDelay = TimeSpan.FromMilliseconds(100);
        await app.LoginAsync();
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { relaunchVrchatAfterCrash = relaunch });
        var pc = await app.ConnectDesktopAsync(clientId);
        await pc.GameStateAsync(running: true, steamVrRunning: true);
        await pc.SendLogAsync([GameLog.UserAuthenticated(app.AccountId!, "Me"), .. extra, GameLog.Location(Here, "Crash")]);
        return (app, pc);
    }

    [Test]
    public async Task A_crash_relaunches_into_the_last_instance()
    {
        var (app, pc) = await PlayingAsync("pc-crash", relaunch: true);
        await using var _ = app;
        await pc.GameStateAsync(running: false, steamVrRunning: true, closedGracefully: false);

        var launch = (await pc.NextActionAsync()).LaunchVrchat;
        await Assert.That(launch.LaunchUrl).IsEqualTo($"vrchat://launch?ref=vrcx.app&id={Here}");
        await Assert.That(launch.DesktopMode).IsFalse();
        await using var db = app.CreateDbContext();
        await Assert.That(await db.GameLogEvents.CountAsync(e => e.Data == CrashRelaunch.Message && e.InstanceLocation == Here)).IsEqualTo(1);

        // A second crash within two minutes is a crash loop: left alone.
        await pc.GameStateAsync(running: true, steamVrRunning: true);
        await pc.SendLogAsync(GameLog.Location(Here, "Crash"));
        await pc.GameStateAsync(running: false, steamVrRunning: true, closedGracefully: false);
        await Assert.That(async () => await pc.NextActionAsync(TimeSpan.FromSeconds(1))).Throws<TimeoutException>();
    }

    // A crash relaunch started VRChat in profile 0 whatever profile the crashed game ran in, so it
    // could rejoin on another account. The relaunch is marked as one, and the agent starts it with the
    // arguments it read from the crashed game's process, its --profile among them (agent/src/game.rs,
    // the original's GetRelaunchArguments); the server still sends no arguments. A launch from the web
    // client is not marked (DesktopActionTests).
    [Test, Regressions.Issue(645), Regressions.Pr(1953)]
    public async Task Issue_645_a_crash_relaunch_asks_the_agent_for_the_crashed_games_profile()
    {
        var (app, pc) = await PlayingAsync("pc-crash-profile", relaunch: true);
        await using var _ = app;
        await pc.GameStateAsync(running: false, steamVrRunning: true, closedGracefully: false);

        var launch = (await pc.NextActionAsync()).LaunchVrchat;
        await Assert.That(launch.AfterCrash).IsTrue();
        // A profile sent here would stand against the crashed game's own.
        await Assert.That(launch.HasProfile).IsFalse();
        await Assert.That(launch.LaunchUrl).IsEqualTo($"vrchat://launch?ref=vrcx.app&id={Here}");
        await Assert.That(launch.AllowSecondInstance).IsFalse();
    }

    [Test]
    public async Task A_desktop_mode_crash_relaunches_in_desktop_mode_without_SteamVR()
    {
        var (app, pc) = await PlayingAsync("pc-crash-novr", relaunch: true, GameLog.DesktopMode());
        await using var _ = app;
        await pc.GameStateAsync(running: false, steamVrRunning: false, closedGracefully: false);
        await Assert.That((await pc.NextActionAsync()).LaunchVrchat.DesktopMode).IsTrue();
    }

    // Upstream 0fd1bd01: the agent started while a --no-vr game ran, so the log's desktop-mode line was
    // never sent. The process's arguments say it, and the crash is relaunched as a desktop-mode one:
    // after the short wait and with SteamVR closed.
    [Test]
    public async Task A_crash_of_a_game_started_with_no_vr_relaunches_in_desktop_mode_without_SteamVR()
    {
        var (app, pc) = await PlayingAsync("pc-crash-novr-args", relaunch: true);
        await using var _ = app;
        await pc.GameStateAsync(running: true, steamVrRunning: false, launchArguments: "--profile=2 --no-vr");
        await pc.GameStateAsync(running: false, steamVrRunning: false, closedGracefully: false, launchArguments: "--profile=2 --no-vr");

        var launch = (await pc.NextActionAsync()).LaunchVrchat;
        await Assert.That(launch.DesktopMode).IsTrue();
        await Assert.That(launch.AfterCrash).IsTrue();
    }

    [Test]
    public async Task A_quit_SteamVR_closing_or_the_setting_off_does_not_relaunch()
    {
        foreach (var (id, relaunch, steamVr, graceful) in new[] { ("pc-quit", true, true, true), ("pc-vr-closed", true, false, false), ("pc-off", false, true, false) })
        {
            var (app, pc) = await PlayingAsync(id, relaunch);
            await using var _ = app;
            await pc.GameStateAsync(running: false, steamVrRunning: steamVr, closedGracefully: graceful);
            await Assert.That(async () => await pc.NextActionAsync(TimeSpan.FromSeconds(1))).Throws<TimeoutException>();
        }
    }
}

// VRChat's config.json, registry and local moderations relayed to the PC, and the registry backups
// kept here (the original's VRCX_VRChatRegistryBackups).
public sealed class AgentVrchatTests
{
    private const string Registry = """{"LOGGING_ENABLED":{"data":1,"type":4},"FOV":{"data":0.5,"type":100}}""";

    [Test]
    public async Task Config_registry_keys_and_moderations_reach_the_pc()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-vrc");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var write = app.Api.PutAsJsonAsync(app.AccountPath("agent/vrchat-config"), new { json = """{"cache_size":30}""" });
        var action = await pc.NextActionAsync();
        await Assert.That(action.WriteVrchatConfig.Json).IsEqualTo("""{"cache_size":30}""");
        await pc.CompleteAsync(action);
        await Assert.That((await write).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        var set = app.Api.PutAsJsonAsync(app.AccountPath("agent/vrchat-registry/keys/LOGGING_ENABLED"), new { value = "1", type = 4 });
        action = await pc.NextActionAsync();
        await Assert.That(action.SetVrchatRegistryKey.Key).IsEqualTo("LOGGING_ENABLED");
        await Assert.That(action.SetVrchatRegistryKey.ValueJson).IsEqualTo("\"1\"");
        await Assert.That(action.SetVrchatRegistryKey.Type).IsEqualTo(4);
        await pc.CompleteAsync(action);
        await set;

        var hide = app.Api.PutAsJsonAsync(app.AccountPath("agent/local-moderations/usr_other"), new { type = 4 });
        action = await pc.NextActionAsync();
        await Assert.That(action.SetLocalModeration.CurrentUserId).IsEqualTo(app.AccountId!);
        await Assert.That(action.SetLocalModeration.UserId).IsEqualTo("usr_other");
        await pc.CompleteAsync(action, ActionStatus.NotFound, "VRChat has no local moderation list for this user yet");
        await Assert.That((await hide).StatusCode).IsEqualTo(HttpStatusCode.NotFound);

        var delete = app.Api.PostAsJsonAsync(app.AccountPath("agent/vrchat-registry/delete"), new { confirm = true });
        action = await pc.NextActionAsync();
        await Assert.That(action.DeleteVrchatRegistry.Confirm_).IsTrue();
        await pc.CompleteAsync(action);
        await delete;
    }

    [Test]
    public async Task Config_registry_and_moderation_reads_and_a_restore_reach_the_pc()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-vrc-read");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var config = app.Api.GetAsync(app.AccountPath("agent/vrchat-config"));
        var action = await pc.NextActionAsync();
        await Assert.That(action.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.ReadVrchatConfig);
        await pc.CompleteAsync(action, json: """{"cache_size":30}""");
        await Assert.That((await (await config).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("cache_size").GetInt32()).IsEqualTo(30);

        var registry = app.Api.GetAsync(app.AccountPath("agent/vrchat-registry"));
        action = await pc.NextActionAsync();
        await Assert.That(action.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.ReadVrchatRegistry);
        await pc.CompleteAsync(action, json: Registry);
        await Assert.That((await (await registry).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("FOV").GetProperty("type").GetInt32()).IsEqualTo(100);

        var key = app.Api.GetAsync(app.AccountPath("agent/vrchat-registry/keys/LOGGING_ENABLED"));
        action = await pc.NextActionAsync();
        await Assert.That(action.ReadVrchatRegistryKey.Key).IsEqualTo("LOGGING_ENABLED");
        await pc.CompleteAsync(action, json: """{"value":1}""");
        await Assert.That((await key).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var moderations = app.Api.GetAsync(app.AccountPath("agent/local-moderations"));
        action = await pc.NextActionAsync();
        await Assert.That(action.ReadLocalModerations.CurrentUserId).IsEqualTo(app.AccountId!);
        await pc.CompleteAsync(action, json: "{}");
        await Assert.That((await moderations).StatusCode).IsEqualTo(HttpStatusCode.OK);

        var restore = app.Api.PostAsJsonAsync(app.AccountPath("agent/vrchat-registry/restore"), new { data = System.Text.Json.JsonDocument.Parse(Registry).RootElement, confirm = true });
        action = await pc.NextActionAsync();
        await Assert.That(action.WriteVrchatRegistry.Confirm).IsTrue();
        await Assert.That(System.Text.Json.JsonDocument.Parse(action.WriteVrchatRegistry.Json).RootElement.GetProperty("LOGGING_ENABLED").GetProperty("type").GetInt32()).IsEqualTo(4);
        await pc.CompleteAsync(action);
        await Assert.That((await restore).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task A_backup_is_kept_listed_restored_and_forgotten()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-backup");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var create = app.Api.PostAsJsonAsync(app.AccountPath("registry-backups"), new { name = "Before update" });
        var action = await pc.NextActionAsync();
        await Assert.That(action.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.ReadVrchatRegistry);
        await pc.CompleteAsync(action, json: Registry);
        var created = await (await create).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        var id = created.GetProperty("id").GetInt64();

        var list = await app.GetJsonAsync(app.AccountPath("registry-backups"));
        await Assert.That(list.GetArrayLength()).IsEqualTo(1);
        await Assert.That(list[0].GetProperty("name").GetString()).IsEqualTo("Before update");
        await Assert.That(list[0].GetProperty("data").GetProperty("FOV").GetProperty("type").GetInt32()).IsEqualTo(100);

        var restore = app.Api.PostAsJsonAsync(app.AccountPath($"registry-backups/{id}/restore"), new { confirm = true });
        action = await pc.NextActionAsync();
        await Assert.That(action.WriteVrchatRegistry.Confirm).IsTrue();
        await Assert.That(System.Text.Json.JsonDocument.Parse(action.WriteVrchatRegistry.Json).RootElement.GetProperty("LOGGING_ENABLED").GetProperty("data").GetInt32()).IsEqualTo(1);
        await pc.CompleteAsync(action);
        await Assert.That((await restore).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        await app.Api.DeleteAsync(app.AccountPath($"registry-backups/{id}"));
        await Assert.That((await app.GetJsonAsync(app.AccountPath("registry-backups"))).GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task The_start_check_backs_up_when_due_and_offers_a_restore_once_the_registry_is_gone()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-auto");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        async Task<bool> CheckAsync(ActionStatus status, string json = "")
        {
            var check = app.Api.PostAsync(app.AccountPath("registry-backups/check"), null);
            await pc.CompleteAsync(await pc.NextActionAsync(), status, status == ActionStatus.Ok ? "" : "none", json);
            return (await (await check).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("askRestore").GetBoolean();
        }

        // With the registry there and no backup yet: an auto backup (it reads the registry once more).
        var first = app.Api.PostAsync(app.AccountPath("registry-backups/check"), null);
        await pc.CompleteAsync(await pc.NextActionAsync(), json: Registry);
        await pc.CompleteAsync(await pc.NextActionAsync(), json: Registry);
        await Assert.That((await (await first).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("askRestore").GetBoolean()).IsFalse();
        var list = await app.GetJsonAsync(app.AccountPath("registry-backups"));
        await Assert.That(list.GetArrayLength()).IsEqualTo(1);
        await Assert.That(list[0].GetProperty("name").GetString()).IsEqualTo("Auto Backup");

        // Not due again within three days: only the check's read.
        await Assert.That(await CheckAsync(ActionStatus.Ok, Registry)).IsFalse();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("registry-backups"))).GetArrayLength()).IsEqualTo(1);

        // The registry gone: asked once, not again for the same backup.
        await Assert.That(await CheckAsync(ActionStatus.NotFound)).IsTrue();
        await Assert.That(await CheckAsync(ActionStatus.NotFound)).IsFalse();
    }

    // VRChat keeps its PlayerPrefs strings as binary values ending in a NUL, and the agent reads them
    // as the original does, NUL included. Postgres' jsonb cannot hold \u0000, so every backup of a
    // real registry failed (Postgres 22P05) and the start check answered 500.
    [Test]
    public async Task A_registry_string_ending_in_nul_is_backed_up_and_restored_byte_for_byte()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-nul");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        const string registry = """{"VRC_CURRENT_LANGUAGE":{"data":"en\u0000","type":3},"LOGGING_ENABLED":{"data":1,"type":4}}""";

        var check = app.Api.PostAsync(app.AccountPath("registry-backups/check"), null);
        await pc.CompleteAsync(await pc.NextActionAsync(), json: registry);
        await pc.CompleteAsync(await pc.NextActionAsync(), json: registry);
        await VrcxScenario.EnsureSuccessAsync(await check, "check");

        var list = await app.GetJsonAsync(app.AccountPath("registry-backups"));
        await Assert.That(list.GetArrayLength()).IsEqualTo(1);
        await Assert.That(list[0].GetProperty("data").GetProperty("VRC_CURRENT_LANGUAGE").GetProperty("data").GetString()).IsEqualTo("en\0");

        var restore = app.Api.PostAsJsonAsync(app.AccountPath($"registry-backups/{list[0].GetProperty("id").GetInt64()}/restore"), new { confirm = true });
        var action = await pc.NextActionAsync();
        var written = System.Text.Json.JsonDocument.Parse(action.WriteVrchatRegistry.Json).RootElement;
        await Assert.That(written.GetProperty("VRC_CURRENT_LANGUAGE").GetProperty("data").GetString()).IsEqualTo("en\0");
        await pc.CompleteAsync(action);
        await Assert.That((await restore).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }
}

// runCheckVRChatDebugLoggingFlow: the game log needs VRChat's debug logging, so it is turned back on.
public sealed class DebugLoggingCheckTests
{
    [Test]
    public async Task Logging_turned_off_is_turned_back_on_and_the_page_is_told()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Services.GetRequiredService<DebugLoggingCheck>().Delay = TimeSpan.FromMilliseconds(50);
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-logging");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        using var events = app.Services.GetRequiredService<ILiveEventBus>().Subscribe();
        // An event's time is the server's clock, which the scenario moves, not the wall clock.
        app.Time.Advance(TimeSpan.FromDays(2));

        await pc.GameStateAsync(running: true, steamVrRunning: false);
        var read = await pc.NextActionAsync();
        await Assert.That(read.ReadVrchatRegistryKey.Key).IsEqualTo("LOGGING_ENABLED");
        await pc.CompleteAsync(read, json: """{"value":0}""");
        var set = await pc.NextActionAsync();
        await Assert.That(set.SetVrchatRegistryKey.ValueJson).IsEqualTo("\"1\"");
        await Assert.That(set.SetVrchatRegistryKey.Type).IsEqualTo(4);
        await pc.CompleteAsync(set);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ServerEvent? alerted = null;
        while (alerted?.AgentAlert is null) alerted = await events.Reader.ReadAsync(wait.Token);
        var alert = alerted.AgentAlert;
        await Assert.That(alert.Kind).IsEqualTo(AgentAlertKind.DebugLoggingEnabled);
        await Assert.That(alerted.At.ToDateTimeOffset()).IsBetween(app.Time.GetUtcNow().AddMinutes(-1), app.Time.GetUtcNow());
        await Assert.That(alert.AccountId).IsEqualTo(app.AccountId!);

        // Already on: nothing written.
        await pc.GameStateAsync(running: false, steamVrRunning: false);
        await pc.CompleteAsync(await pc.NextActionAsync(), json: """{"value":1}""");
        await Assert.That(async () => await pc.NextActionAsync(TimeSpan.FromMilliseconds(500))).Throws<TimeoutException>();
    }
}

// VRChat's asset bundle cache on the PC, and the original's auto cache management on game stop.
public sealed class AgentCacheTests
{
    [Test]
    public async Task Cache_actions_reach_the_pc_with_the_entry()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-cache");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var check = app.Api.PostAsJsonAsync(app.AccountPath("agent/cache/check"), new { id = "file_a", version = 3, variant = "security", variantVersion = 2 });
        var action = await pc.NextActionAsync();
        await Assert.That(action.CheckCache.Id).IsEqualTo("file_a");
        await Assert.That(action.CheckCache.Version).IsEqualTo(3);
        await Assert.That(action.CheckCache.Variant).IsEqualTo("security");
        await Assert.That(action.CheckCache.VariantVersion).IsEqualTo(2);
        await pc.CompleteAsync(action, json: """{"size":10,"locked":false,"path":"C:/c/x"}""");
        await Assert.That((await (await check).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("size").GetInt64()).IsEqualTo(10);

        var clear = app.Api.PostAsJsonAsync(app.AccountPath("agent/cache/clear"), new { confirm = true });
        action = await pc.NextActionAsync();
        await Assert.That(action.ClearCache.Confirm_).IsTrue();
        await pc.CompleteAsync(action);
        await Assert.That((await clear).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    [Test]
    public async Task Cache_info_delete_sweep_and_print_crop_reach_the_pc()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-cache-more");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var info = app.Api.GetAsync(app.AccountPath("agent/cache"));
        var action = await pc.NextActionAsync();
        await Assert.That(action.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.GetCacheInfo);
        await pc.CompleteAsync(action, json: """{"totalSize":42}""");
        await Assert.That((await (await info).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("totalSize").GetInt64()).IsEqualTo(42);

        var delete = app.Api.PostAsJsonAsync(app.AccountPath("agent/cache/delete"), new { id = "file_a", version = 3 });
        action = await pc.NextActionAsync();
        await Assert.That(action.DeleteCacheEntry.Id).IsEqualTo("file_a");
        await Assert.That(action.DeleteCacheEntry.Version).IsEqualTo(3);
        await pc.CompleteAsync(action);
        await Assert.That((await delete).StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        var sweep = app.Api.PostAsync(app.AccountPath("agent/cache/sweep"), null);
        action = await pc.NextActionAsync();
        await Assert.That(action.ActionCase).IsEqualTo(ClientAction.ActionOneofCase.SweepCache);
        await pc.CompleteAsync(action, json: """["file_old"]""");
        await Assert.That((await (await sweep).Content.ReadFromJsonAsync<System.Text.Json.JsonElement>())[0].GetString()).IsEqualTo("file_old");

        var crop = app.Api.PostAsJsonAsync(app.AccountPath("agent/prints/crop"), new { confirm = true });
        action = await pc.NextActionAsync();
        await Assert.That(action.CropPrints.Confirm).IsTrue();
        await pc.CompleteAsync(action, json: """{"cropped":2}""");
        await Assert.That((await crop).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task Stopping_the_game_sweeps_the_cache_only_with_the_setting_on()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-sweep");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        await pc.GameStateAsync(running: true, steamVrRunning: false);
        await pc.GameStateAsync(running: false, steamVrRunning: false, closedGracefully: true);
        await Assert.That(async () => await pc.NextActionAsync(TimeSpan.FromMilliseconds(800))).Throws<TimeoutException>();

        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoSweepVrchatCache = true });
        await pc.NextAgentSettingsAsync();
        await pc.GameStateAsync(running: true, steamVrRunning: false);
        await pc.GameStateAsync(running: false, steamVrRunning: false, closedGracefully: true);
        await Assert.That((await pc.NextActionAsync()).ActionCase).IsEqualTo(ClientAction.ActionOneofCase.SweepCache);
    }
}

// The original's save prints, stickers and emoji options, through the PC's agent.
public sealed class MediaSaverTests
{
    private const string PrintId = "prnt_0e8c4e32-7444-44ea-ade4-313c010d4bae";
    private const string InventoryId = "inv_0e8c4e32-7444-44ea-ade4-313c010d4bae";

    private sealed class PngFetcher : VRCX.Common.Services.Images.IImageFetcher
    {
        public static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9, 9];

        public Task<VRCX.Common.Services.Images.DownloadedImage?> FetchAsync(Uri url, CancellationToken ct) =>
            Task.FromResult<VRCX.Common.Services.Images.DownloadedImage?>(new(new MemoryStream(Png)));
    }

    [Test]
    public async Task Urls_and_file_names_are_the_originals()
    {
        await Assert.That(MediaSaver.PrintIdOf($"https://api.vrchat.cloud/api/1/prints/{PrintId}")).IsEqualTo(PrintId);
        await Assert.That(MediaSaver.PrintIdOf("https://api.vrchat.cloud/api/1/prints/user/usr_x")).IsNull();
        await Assert.That(MediaSaver.InventoryOf($"https://api.vrchat.cloud/api/1/user/usr_a/inventory/{InventoryId}")).IsEqualTo(("usr_a", InventoryId));
        var created = DateTimeOffset.Parse("2024-11-03T15:14:25.757Z");
        var date = MediaSaver.PrintDate(created, null, 60, DateTimeOffset.UtcNow);
        await Assert.That(MediaSaver.PrintFileName("Author", date, PrintId)).IsEqualTo($"Author_2024-11-03_16-14-25.757_{PrintId}.png");
        await Assert.That(MediaSaver.StickerFileName("Me", "2024-11-03T16:14:25.757Z", InventoryId)).IsEqualTo($"Me_2024-11-03_16-14-25.757_{InventoryId}.png");
        var animated = System.Text.Json.JsonDocument.Parse("""{"animationStyle":"bats","frames":4,"framesOverTime":10}""").RootElement;
        await Assert.That(MediaSaver.EmojiFileName("Me_inv", animated)).IsEqualTo("Me_inv_batsanimationStyle_4frames_10fps_linearloopStyle.png");
        var still = System.Text.Json.JsonDocument.Parse("""{"animationStyle":"aura"}""").RootElement;
        await Assert.That(MediaSaver.EmojiFileName("Me_inv", still)).IsEqualTo("Me_inv_auraanimationStyle.png");
    }

    // With the option on, no sticker placed in an instance was saved to the folder.
    [Test, Regressions.Issue(1271), Regressions.Pr(985), Regressions.Pr(1068)]
    public async Task Issue_1271_a_print_and_a_sticker_seen_in_the_log_are_saved_on_the_pc()
    {
        MediaSaver.Spacing = TimeSpan.Zero;
        await using var app = await VrcxScenario.StartAsync(new() { ConfigureServices = s => s.Replace(ServiceDescriptor.Singleton<VRCX.Common.Services.Images.IImageFetcher>(new PngFetcher())) });
        await app.LoginAsync();
        app.Vrchat
            .Json($"prints/{PrintId}", $$$"""{"id":"{{{PrintId}}}","authorName":"Author","timestamp":"2024-11-03T15:14:25.757Z","files":{"image":"https://api.vrchat.cloud/api/1/file/file_p/1/file"}}""")
            .Json($"user/usr_b/inventory/{InventoryId}", """{"itemType":"sticker","flags":["ugc"],"created_at":"2024-11-03T16:14:25.757Z","metadata":{"imageUrl":"https://api.vrchat.cloud/api/1/file/file_s/1/file"}}""");
        await using var pc = await app.ConnectDesktopAsync("pc-media");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        // Off: nothing is saved.
        await pc.SendLogAsync(GameLog.ApiRequest($"https://api.vrchat.cloud/api/1/prints/{PrintId}"));
        await Assert.That(async () => await pc.NextActionAsync(TimeSpan.FromMilliseconds(800))).Throws<TimeoutException>();

        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { saveInstancePrints = true, cropInstancePrints = true, saveInstanceStickers = true });
        await pc.NextAgentSettingsAsync();
        await pc.SendLogAsync(GameLog.StickerSpawn("usr_b", "Bee", InventoryId));
        var action = await pc.NextActionAsync();
        await Assert.That(action.SaveMedia.Kind).IsEqualTo(MediaKind.Sticker);
        await Assert.That(action.SaveMedia.MonthFolder).IsEqualTo("2024-11");
        await Assert.That(action.SaveMedia.FileName).IsEqualTo($"Bee_2024-11-03_16-14-25.757_{InventoryId}.png");
        await Assert.That(action.SaveMedia.Data.ToByteArray()).IsEquivalentTo(PngFetcher.Png);
        await pc.CompleteAsync(action, json: """{"path":"x"}""");

        // A print seen while the option was off is saved when seen again with it on.
        await pc.SendLogAsync(GameLog.ApiRequest($"https://api.vrchat.cloud/api/1/prints/{PrintId}"));
        action = await pc.NextActionAsync();
        await Assert.That(action.SaveMedia.Kind).IsEqualTo(MediaKind.Print);
        await Assert.That(action.SaveMedia.Crop).IsTrue();
        await Assert.That(action.SaveMedia.FileName).IsEqualTo($"Author_2024-11-03_15-14-25.757_{PrintId}.png");
        await pc.CompleteAsync(action, json: """{"path":"x"}""");

        // Seen twice: saved once.
        await pc.SendLogAsync(GameLog.ApiRequest($"https://api.vrchat.cloud/api/1/prints/{PrintId}"));
        await Assert.That(async () => await pc.NextActionAsync(TimeSpan.FromMilliseconds(800))).Throws<TimeoutException>();
    }
}

// Export to Calendar, opened by the PC's agent. What the agent shows as notifications and on the
// wrist is decided by the server and tested in NotificationRouterTests.
public sealed class AgentCalendarTests
{
    [Test]
    public async Task Export_to_calendar_sends_the_events_ics_to_the_pc()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        const string ics = "BEGIN:VCALENDAR\r\nEND:VCALENDAR";
        app.Vrchat.Json("calendar/grp_a/cal_b.ics", ics);
        await using var pc = await app.ConnectDesktopAsync("pc-calendar");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        var opened = app.Api.PostAsync(app.AccountPath("calendar/grp_a/cal_b/open-on-pc"), null);
        var action = await pc.NextActionAsync();
        await Assert.That(action.OpenCalendarFile.Ics).IsEqualTo(ics);
        await pc.CompleteAsync(action);
        await Assert.That((await opened).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }
}

public sealed class DiscordPresenceTests
{
    private const string Here = "wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b:12345~friends(usr_me)~region(eu)";

    private static PresenceInput Input(string location, string? status = "active", string? video = null) => new(
        VrchatLocation.Parse(location), DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000), "The Black Cat", "https://img/thumb.png",
        40, true, null, 3, false, status, video, video is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_100_000), video is null ? 0 : 200);

    [Test]
    public async Task The_presence_is_the_originals()
    {
        var on = new AccountSettings { DiscordActive = true };
        var p = DiscordPresenceService.Build(Input(Here), on, DateTimeOffset.UtcNow);
        await Assert.That(p.Active).IsTrue();
        await Assert.That(p.Details).IsEqualTo("The Black Cat");
        await Assert.That(p.State).IsEqualTo("Friends #12345 (VR)");
        await Assert.That(p.LargeImageKey).IsEqualTo("https://img/thumb.png");
        await Assert.That(p.SmallImageKey).IsEqualTo("active");
        await Assert.That(p.DetailsUrl).IsEqualTo("https://vrchat.com/home/world/wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b");
        await Assert.That((p.PartySize, p.PartyMax)).IsEqualTo((3u, 40u));
        await Assert.That(p.StartTime).IsEqualTo(1_700_000_000_000);
        await Assert.That(p.ButtonUrl).IsEqualTo("");
        await Assert.That(p.AppId).IsEqualTo(DiscordPresenceService.VrchatAppId);

        // Busy hides the instance.
        var busy = DiscordPresenceService.Build(Input(Here, "busy"), on, DateTimeOffset.UtcNow);
        await Assert.That(busy.Details).IsEqualTo("Private World");
        await Assert.That((busy.State, busy.PartyMax, busy.StartTime, busy.LargeImageKey)).IsEqualTo(("", 0u, 0UL, "vrchat"));

        // A public instance gets the Join button when asked, and a video in a dance world its app.
        const string pypy = "wrld_f20326da-f1ac-45fc-a062-609723b097b1:1";
        var dance = DiscordPresenceService.Build(Input(pypy, video: "Song"), on with { DiscordJoinButton = true }, DateTimeOffset.UtcNow);
        await Assert.That(dance.ButtonUrl).IsEqualTo("https://vrchat.com/home/launch?worldId=wrld_f20326da-f1ac-45fc-a062-609723b097b1&instanceId=1");
        await Assert.That((dance.Details, dance.AppId, dance.LargeImageKey, dance.ActivityType)).IsEqualTo(("Song", "784094509008551956", "pypy", 2u));
        await Assert.That(dance.EndTime - dance.StartTime).IsEqualTo(200_000);

        await Assert.That(DiscordPresenceService.Build(Input(Here), new AccountSettings(), DateTimeOffset.UtcNow).Active).IsFalse();
        await Assert.That(DiscordPresenceService.LimitBytes(new string('é', 100), 127).Length).IsEqualTo(63);
    }

    [Test]
    public async Task Statuses_get_the_originals_names_and_icons()
    {
        await Assert.That(DiscordPresenceService.StatusInfo("active", true)).IsEqualTo(("Active", "active", false));
        await Assert.That(DiscordPresenceService.StatusInfo("join me", true)).IsEqualTo(("Join Me", "joinme", false));
        await Assert.That(DiscordPresenceService.StatusInfo("ask me", false)).IsEqualTo(("Ask Me", "askme", false));
        await Assert.That(DiscordPresenceService.StatusInfo("ask me", true)).IsEqualTo(("Ask Me", "askme", true));
        await Assert.That(DiscordPresenceService.StatusInfo("busy", false)).IsEqualTo(("Do Not Disturb", "busy", true));
        await Assert.That(DiscordPresenceService.StatusInfo("gone", false)).IsEqualTo(("Offline", "offline", true));
        await Assert.That(DiscordPresenceService.StatusInfo("", false)).IsEqualTo(("Offline", "offline", true));
    }

    [Test]
    public async Task Dance_and_cinema_worlds_have_their_own_apps()
    {
        foreach (var pypy in new[] { "wrld_f20326da-f1ac-45fc-a062-609723b097b1", "wrld_10e5e467-fc65-42ed-8957-f02cace1398c", "wrld_04899f23-e182-4a8d-b2c7-2c74c7c15534" })
            await Assert.That(DiscordPresenceService.RpcWorldOf(pypy)).IsEqualTo(new DiscordPresenceService.Rpc(2, 2, "784094509008551956", "pypy"));
        await Assert.That(DiscordPresenceService.RpcWorldOf("wrld_42377cf1-c54f-45ed-8996-5875b0573a83")!.BigIcon).IsEqualTo("vr_dancing");
        await Assert.That(DiscordPresenceService.RpcWorldOf("wrld_52bdcdab-11cd-4325-9655-0fb120846945")!.BigIcon).IsEqualTo("zuwa_zuwa_dance");
        foreach (var ls in new[] { "wrld_74970324-58e8-4239-a17b-2c59dfdf00db", "wrld_db9d878f-6e76-4776-8bf2-15bcdd7fc445", "wrld_435bbf25-f34f-4b8b-82c6-cd809057eb8e", "wrld_f767d1c8-b249-4ecc-a56f-614e433682c8" })
            await Assert.That(DiscordPresenceService.RpcWorldOf(ls)).IsEqualTo(new DiscordPresenceService.Rpc(3, 2, "968292722391785512", "ls_media"));
        await Assert.That(DiscordPresenceService.RpcWorldOf("wrld_266523e8-9161-40da-acd0-6bd82e075833")!.AppId).IsEqualTo("1095440531821170820");
        await Assert.That(DiscordPresenceService.RpcWorldOf("wrld_x")).IsNull();
        await Assert.That(DiscordPresenceService.RpcWorldOf("")).IsNull();
    }

    [Test]
    public async Task Only_a_real_instance_is_shown()
    {
        var on = new AccountSettings { DiscordActive = true };
        foreach (var location in new[] { "offline", "private", "", "traveling" })
            await Assert.That(DiscordPresenceService.Build(Input(location), on, DateTimeOffset.UtcNow).Active).IsFalse();
        var desktop = DiscordPresenceService.Build(Input(Here) with { GameNoVr = true }, on, DateTimeOffset.UtcNow);
        await Assert.That(desktop.State).IsEqualTo("Friends #12345 (Desktop)");
    }

    // A group members only instance showed its world on Discord although world details were off
    // while in private.
    [Test, Regressions.Issue(1393)]
    public async Task Issue_1393_a_members_only_group_instance_shows_no_world_details_while_private_ones_are_hidden()
    {
        const string members = "wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b:12345~group(grp_club)~groupAccessType(members)~region(eu)";
        var hidden = new AccountSettings { DiscordActive = true, DiscordHideInvite = true, DiscordInstance = true, DiscordJoinButton = true };

        var shown = DiscordPresenceService.Build(Input(members), hidden, DateTimeOffset.UtcNow);

        await Assert.That((shown.Details, shown.State, shown.DetailsUrl, shown.PartyId)).IsEqualTo(("Private World", "", "", ""));
        await Assert.That((shown.PartyMax, shown.StartTime, shown.LargeImageKey, shown.ButtonUrl)).IsEqualTo((0u, 0UL, "vrchat", ""));
        // With the setting on, the same instance is shown.
        var open = DiscordPresenceService.Build(Input(members), hidden with { DiscordHideInvite = false }, DateTimeOffset.UtcNow);
        await Assert.That(open.Details).IsEqualTo("The Black Cat");
    }

    [Test, Regressions.Issue(403)]
    public async Task Issue_403_the_pc_shows_the_presence_while_playing_and_clears_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-discord");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { discordActive = true, discordInstance = true, discordHideInvite = true, discordShowPlatform = true, discordWorldIntegration = true });
        await pc.NextAgentSettingsAsync();
        await pc.GameStateAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));

        var action = await pc.NextActionAsync();
        while (!action.SetDiscordPresence.Active) action = await pc.NextActionAsync();
        await Assert.That(action.SetDiscordPresence.State).IsEqualTo("Friends #12345 (VR)");
        await Assert.That(action.SetDiscordPresence.PartyId).IsEqualTo("wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b:12345");

        await pc.GameStateAsync(false);
        action = await pc.NextActionAsync();
        await Assert.That(action.SetDiscordPresence.Active).IsFalse();
    }

    // Hiding the instance used to prevent showing the platform on its own.
    [Test, Regressions.Issue(480)]
    public async Task Issue_480_platform_and_age_requirement_are_opt_in_without_instance_details()
    {
        var now = DateTimeOffset.UtcNow;
        var gated = Input(Here + "~ageGate");
        var hidden = new AccountSettings { DiscordActive = true, DiscordInstance = false };
        await Assert.That(DiscordPresenceService.Build(gated, hidden, now).State).IsEmpty();
        var platform = hidden with { DiscordPlatformWithoutInstance = true };
        var vr = DiscordPresenceService.Build(gated, platform, now);
        await Assert.That(vr.State).IsEqualTo("(VR)");
        await Assert.That(vr.PartySize).IsEqualTo(0u);
        var both = platform with { DiscordShowAgeGate = true };
        await Assert.That(DiscordPresenceService.Build(gated with { GameNoVr = true }, both, now).State).IsEqualTo("18+ (Desktop)");
        await Assert.That(DiscordPresenceService.Build(Input(Here), both, now).State).IsEqualTo("(VR)");
        await Assert.That(DiscordPresenceService.Build(gated with { Status = "busy" }, both, now).State).IsEmpty();
        await Assert.That(DiscordPresenceService.Build(gated, hidden with { DiscordShowAgeGate = true }, now).State).IsEqualTo("18+");
    }

    // People asked to keep "Playing VRChat" or to have the world's name instead, and to turn off the
    // platform and the dance worlds' own apps.
    [Test, Regressions.Issue(1331), Regressions.Issue(1309)]
    public async Task Issue_1331_the_activity_name_platform_and_world_integration_are_the_users_choice()
    {
        var on = new AccountSettings { DiscordActive = true };

        var plain = DiscordPresenceService.Build(Input(Here), on, DateTimeOffset.UtcNow);
        // 0 is Discord's "show the app's name", 2 "show the details line", where the world's name is.
        await Assert.That(plain.StatusDisplayType).IsEqualTo(0u);
        var named = DiscordPresenceService.Build(Input(Here), on with { DiscordWorldNameAsDiscordStatus = true }, DateTimeOffset.UtcNow);
        await Assert.That((named.StatusDisplayType, named.Details)).IsEqualTo((2u, "The Black Cat"));

        var noPlatform = DiscordPresenceService.Build(Input(Here), on with { DiscordShowPlatform = false }, DateTimeOffset.UtcNow);
        await Assert.That(noPlatform.State).IsEqualTo("Friends #12345");

        const string pypy = "wrld_f20326da-f1ac-45fc-a062-609723b097b1:1";
        var off = DiscordPresenceService.Build(Input(pypy, video: "Song"), on with { DiscordWorldIntegration = false }, DateTimeOffset.UtcNow);
        await Assert.That((off.AppId, off.Details)).IsEqualTo((DiscordPresenceService.VrchatAppId, "The Black Cat"));
    }

    // Someone playing on a Quest had no presence: it needed VRChat running on the PC. The original
    // then shows where VRChat's API says the account is.
    [Test, Regressions.Issue(1318)]
    public async Task Issue_1318_the_presence_shows_where_the_account_is_while_playing_on_a_quest()
    {
        await using var app = await VrcxScenario.StartAsync();
        // The platform is auth/user's presence.platform, as the original's label reads it.
        var me = app.Vrchat.SetMe(configure: u => u.Set("presence", new JsonObject { ["platform"] = "android" }));
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-discord-quest");
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { discordActive = true, discordInstance = true, discordShowPlatform = true });
        await pc.NextAgentSettingsAsync();
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));

        me.OnlineAt(Here);
        await app.Pipeline.UserLocationAsync(Here);

        var action = await pc.NextActionAsync(TimeSpan.FromSeconds(40));
        while (action.SetDiscordPresence is not { Active: true }) action = await pc.NextActionAsync(TimeSpan.FromSeconds(40));
        await Assert.That(action.SetDiscordPresence.State).Contains("#12345 (Android)");
    }

    // With VRChat running on the PC its log says the instance; once it stops, VRChat does, the
    // destination while the account travels, and nothing once it is offline or logged out. All of it
    // is what the server was already told: nothing more is asked of VRChat.
    [Test, Regressions.Issue(1318)]
    public async Task Issue_1318_the_pcs_log_comes_first_then_what_vrchat_says()
    {
        const string headset = "wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b:222~region(eu)";
        const string next = "wrld_4cf554b4-430c-4f8f-b53e-1f294eed230b:333~region(eu)";
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-discord-sources");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await app.Pipeline.UserLocationAsync(headset);
        async Task<(bool Active, string State, uint Players)> NextAsync(Func<(bool Active, string State, uint Players), bool> ready)
        {
            while (true)
            {
                if ((await pc.NextActionAsync()).SetDiscordPresence is not { } p) continue;
                var seen = (p.Active, p.State, p.PartySize);
                if (ready(seen)) return seen;
            }
        }

        await pc.GameStateAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Club"));
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { discordActive = true, discordInstance = true, discordShowPlatform = true });
        await pc.NextAgentSettingsAsync();
        await Assert.That((await NextAsync(p => p.Active)).State).IsEqualTo("Friends #12345 (VR)");

        var asked = app.Vrchat.Calls.Count;
        await pc.GameStateAsync(false);
        var reported = await NextAsync(p => p.State.Contains("#222"));
        await Assert.That(reported).IsEqualTo((true, "Public #222", 0u));

        await app.Pipeline.UserLocationAsync("traveling", travelingTo: next);
        await Assert.That((await NextAsync(p => !p.State.Contains("#222"))).State).IsEqualTo("Public #333");

        await app.Pipeline.UserLocationAsync("offline");
        await Assert.That((await NextAsync(p => !p.State.Contains("#333"))).Active).IsFalse();
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(asked);

        // A logged out account's stored place is no longer being kept up to date.
        await app.Pipeline.UserLocationAsync(headset);
        await NextAsync(p => p.Active);
        await app.Services.GetRequiredService<IAccountSessionManager>().LogoutAsync(app.AccountId!, CancellationToken.None);
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { discordActive = true, discordInstance = true, discordShowPlatform = false });
        await Assert.That((await NextAsync(_ => true)).Active).IsFalse();
    }

    [Test]
    public async Task Without_the_game_the_platform_is_the_one_vrchat_reports()
    {
        var on = new AccountSettings { DiscordActive = true, DiscordInstance = true };
        foreach (var (platform, label) in new[] { ("standalonewindows", " (PC)"), ("android", " (Android)"), ("ios", " (iOS)"), ("web", ""), ("", ""), ("quest9", " (quest9)") })
        {
            var p = DiscordPresenceService.Build(Input(Here) with { GameRunning = false, Platform = platform }, on, DateTimeOffset.UtcNow);
            await Assert.That(p.State).IsEqualTo($"Friends #12345{label}");
        }
    }

    // The Rich Presence timer kept starting over while the user stayed in the same instance.
    [Test, Regressions.Issue(1325)]
    public async Task Issue_1325_the_presence_timer_counts_on_while_the_instance_does_not_change()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-discord-timer");
        var t = app.Time.GetUtcNow().AddHours(-12);
        t = new DateTimeOffset(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(t));
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { discordActive = true, discordInstance = true, discordShowPlatform = true });
        await pc.NextAgentSettingsAsync();
        await pc.GameStateAsync(true);
        await pc.SendLogAsync(GameLog.Location(Here, "Club").At(t));

        async Task<SetDiscordPresenceFields> NextAsync(Func<SetDiscordPresenceFields, bool> ready)
        {
            while (true)
            {
                var presence = (await pc.NextActionAsync()).SetDiscordPresence;
                if (presence is null) continue;
                var fields = new SetDiscordPresenceFields(presence.Active, presence.State, presence.StartTime, presence.PartySize);
                if (ready(fields)) return fields;
            }
        }
        var first = await NextAsync(p => p.Active);
        await Assert.That(first.StartTime).IsEqualTo((ulong)t.ToUnixTimeMilliseconds());

        // Someone joins, the PC ships the same line again, and the game reports itself running again.
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_guest").At(t.AddHours(3)));
        await Assert.That((await NextAsync(p => p.PartySize > first.PartySize)).StartTime).IsEqualTo(first.StartTime);
        await pc.SendLogAsync(GameLog.Location(Here, "Club").At(t));
        await pc.GameStateAsync(true);
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { discordActive = true, discordInstance = true, discordShowPlatform = false });
        var later = await NextAsync(p => !p.State.Contains("(VR)", StringComparison.Ordinal));
        await Assert.That((later.Active, later.StartTime)).IsEqualTo((true, first.StartTime));
    }

    private sealed record SetDiscordPresenceFields(bool Active, string State, ulong StartTime, uint PartySize);
}
