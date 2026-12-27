using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Live;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// The server decides what an account is notified about: the settings it decides with, and the
// router delivering to the PC's agent, the webhook and open pages. No browser relays anything
// here; where a page is connected it only listens. app.Jobs.NotificationsAsync is one pass of the
// router's loop, which the scenario does not run on its own.
public sealed class NotificationRouterTests
{
    [Test]
    public async Task A_transient_read_failure_retries_the_drained_batch_before_delivery_only()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Online", "Friends"));
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);
        await app.Pipeline.FriendOnlineAsync(alice, Here);
        app.Sql.FailNextRead();
        var routed = await app.Jobs.NotificationsAsync();
        await Assert.That(routed.Single().Channels).Contains("desktop");
        await Assert.That((await pc.NextNotificationAsync()).Title).IsEqualTo("Alice");
        await Assert.That(await app.Jobs.NotificationsAsync()).IsEmpty();
    }

    [Test]
    public async Task A_spoken_watch_reaches_only_the_assigned_pc_even_when_a_browser_owns_audio()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "Online", "Off");
            s["notificationTts"] = "Always";
            s["speechWatches"] = new JsonArray(new JsonObject { ["userId"] = "usr_alice", ["kind"] = "Online" });
        });
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);
        await using var browser = await app.ConnectLiveAsync();
        await browser.SendAsync(new ClientMessage { BrowserDelivery = new BrowserDelivery { AccountId = app.AccountId!, Audio = true } });
        await browser.PingAsync();
        await app.Pipeline.FriendOnlineAsync(alice, "private");
        await RouteAsync(app, pc);
        await Assert.That((await pc.NextNotificationAsync()).Speech).IsEqualTo("Alice has logged in");
        await browser.AssertNoneAsync<BrowserNotification>(n => n.Speech.Length > 0);
    }

    private const string Here = "wrld_n0:100~region(eu)";
    private const string WebhookUrl = "https://hooks.test/api/webhooks/1234/notify-token-AbCd";

    private static string Path(VrcxScenario app, string rest = "") => app.AccountPath("notification-settings" + rest);

    private static async Task<JsonObject> SettingsAsync(VrcxScenario app) =>
        JsonNode.Parse((await app.GetJsonAsync(Path(app))).GetRawText())!.AsObject();

    /// <summary>Saves the settings after <paramref name="change"/>: every toast channel showing always unless it says otherwise.</summary>
    private static async Task SaveAsync(VrcxScenario app, Action<JsonObject>? change = null)
    {
        var settings = (await SettingsAsync(app))["settings"]!.AsObject();
        settings["desktopToast"] = "Always";
        settings["overlayToast"] = "Always";
        change?.Invoke(settings);
        var response = await app.Api.PutAsync(Path(app), JsonContent.Create(settings));
        await VrcxScenario.EnsureSuccessAsync(response, "save notification settings");
    }

    /// <summary>The kind's scope in the channels named, or in every channel but the alarm, which only sounds where a test asks for it.</summary>
    private static void Scope(JsonObject settings, string kind, string scope, params string[] channels)
    {
        foreach (var channel in channels.Length > 0 ? channels : NotificationChannels.All.Where(c => c != NotificationChannels.Alarm))
            if (settings["channels"]![channel]!.AsObject().ContainsKey(kind)) settings["channels"]![channel]![kind] = scope;
    }

    private static async Task SaveWebhookAsync(VrcxScenario app, bool feedNotifications = true, bool sessionAlerts = true) =>
        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PutAsJsonAsync(app.AccountPath("webhook"), new { enabled = true, format = "plain", url = WebhookUrl, feedNotifications, sessionAlerts }), "save webhook");

    private static async Task<FakeDesktop> ConnectPcAsync(VrcxScenario app, bool running = true)
    {
        var pc = await app.ConnectDesktopAsync("pc-notify");
        if (running) await pc.GameRunningAsync(true);
        return pc;
    }

    /// <summary>One pass of the router, and the PC has read everything the pass sent it.</summary>
    private static async Task<IReadOnlyList<RoutedNotification>> RouteAsync(VrcxScenario app, FakeDesktop pc)
    {
        var routed = await app.Jobs.NotificationsAsync();
        await pc.PingAsync();
        return routed;
    }

    /// <summary>Logs in and lets the router pass over the login's sync, so a test's own pass holds only what the test did.</summary>
    private static async Task LoginAsync(VrcxScenario app)
    {
        await app.LoginAsync();
        await app.Jobs.NotificationsAsync();
    }

    [Test]
    public async Task A_status_only_change_keeps_both_wrist_dots_and_the_legacy_sentence()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friend = app.Vrchat.Friend("usr_dots", "Example", u => u.Status("active", "Same"));
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Status", "Friends", "wrist"));
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location(Here, "Here"));
        await RouteAsync(app, pc);
        app.Time.Advance(TimeSpan.FromSeconds(31));
        await app.Pipeline.FriendUpdateAsync(friend.Status("ask me", "Same"));
        await RouteAsync(app, pc);
        var row = pc.Received.Where(m => m.Action?.UpdateWristFeed is not null)
            .Last().Action.UpdateWristFeed.Rows.Single(r => r.Kind == "Status");
        await Assert.That((row.PreviousStatus, row.Status, row.ShortName)).IsEqualTo(("active", "ask me", "Example"));
        await Assert.That(row.Text).IsEqualTo("status is now ask me Same");
    }

    [Test]
    public async Task A_new_trust_level_has_the_old_one_beside_it_on_the_wrist()
    {
        await using var app = await VrcxScenario.StartAsync();
        var friend = app.Vrchat.Friend("usr_trust", "Example", u => u.Trust("system_trust_basic"));
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "TrustLevel", "Friends", "wrist"));
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);
        app.Time.Advance(TimeSpan.FromSeconds(31));
        await app.Pipeline.FriendUpdateAsync(friend.Trust("system_trust_known"));
        await RouteAsync(app, pc);
        var row = pc.Received.Where(m => m.Action?.UpdateWristFeed is not null)
            .Last().Action.UpdateWristFeed.Rows.Single(r => r.Kind == "TrustLevel");
        await Assert.That((row.PreviousTrustLevel, row.ShortText, row.Text)).IsEqualTo(("New User", "User", "Trust level is now User"));
    }

    [Test]
    public async Task The_toast_goes_to_the_playing_pc_even_when_an_idle_one_connected_later()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app);
        await using var playing = await app.ConnectDesktopAsync("pc-playing");
        await playing.GameRunningAsync(true);
        await playing.SendLogAsync(GameLog.Location("wrld_first:1~region(eu)", "First"));
        await using var idle = await app.ConnectDesktopAsync("pc-idle");
        await idle.GameRunningAsync(false);
        await RouteAsync(app, playing);

        await app.Pipeline.FriendAddAsync(app.Vrchat.User("usr_new_friend", "New Friend"));
        await RouteAsync(app, playing);
        await Assert.That((await playing.NextNotificationAsync()).Body).IsEqualTo("is now your friend");
        await idle.PingAsync();
        await Assert.That(idle.Received.Any(m => m.Action?.ShowNotification is not null)).IsFalse();
    }

    [Test]
    public async Task Secondary_games_can_show_a_toast_without_taking_over_the_headset_or_speech()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app);
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new VRCX.Common.VrcxDb.User { Id = "usr_primary", DisplayName = "Primary" });
            db.Accounts.Add(new VRCX.Common.VrcxDb.Account { UserId = "usr_primary", LoggedInAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-secondary", secondaryGameToasts: true);
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(
            GameLog.UserAuthenticated("usr_primary", "Primary").InFile("output_log_2026-01-01_10-00-00.txt"),
            GameLog.UserAuthenticated(app.AccountId!, "Me").InFile("output_log_2026-01-01_10-05-00.txt"));
        await app.Pipeline.FriendAddAsync(app.Vrchat.User("usr_new", "New"));
        await RouteAsync(app, pc);
        var toast = await pc.NextNotificationAsync();
        await Assert.That(toast.Desktop).IsTrue();
        await Assert.That(toast.SteamvrOverlay || toast.Xsoverlay || toast.OvrtoolkitHud || toast.OvrtoolkitWrist || toast.Chime).IsFalse();
        await Assert.That(toast.Speech).IsEmpty();
    }

    [Test]
    public async Task The_friend_list_arriving_at_login_announces_nobody()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await app.LoginAsync();
        await SaveAsync(app, s => s["browserToast"] = "Always");
        await using var pc = await ConnectPcAsync(app);
        await using var live = await app.ConnectLiveAsync();

        var atLogin = await RouteAsync(app, pc);

        await Assert.That(atLogin).IsEmpty();
        await Assert.That(pc.Received.Any(m => m.Action?.ShowNotification is not null)).IsFalse();

        // A friend made afterwards is announced: Friend is On by default.
        var bob = app.Vrchat.User("usr_bob", "Bob");
        await app.Pipeline.FriendAddAsync(bob);
        var later = await RouteAsync(app, pc);
        await Assert.That(later.Select(r => r.Kind)).Contains("Friend");
        await Assert.That((await pc.NextNotificationAsync()).Body).IsEqualTo("is now your friend");
        await Assert.That((await live.WaitForAsync<BrowserNotification>()).Kind).IsEqualTo("Friend");
        await Assert.That(alice.Id).IsEqualTo("usr_alice");
    }

    [Test]
    public async Task An_account_with_nothing_saved_has_the_originals_defaults()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);

        var view = await SettingsAsync(app);

        await Assert.That(view["stored"]!.GetValue<bool>()).IsFalse();
        await Assert.That(view["doNotDisturb"]!.GetValue<bool>()).IsFalse();
        var settings = view["settings"]!;
        await Assert.That(settings["channels"]!.AsObject().Select(c => c.Key).Order().ToArray()).IsEquivalentTo(NotificationChannels.All.Order().ToArray());
        await Assert.That(settings["channels"]!["desktop"]!["OnPlayerJoined"]!.GetValue<string>()).IsEqualTo("VIP");
        await Assert.That(settings["channels"]!["webhook"]!["Online"]!.GetValue<string>()).IsEqualTo("VIP");
        await Assert.That(settings["channels"]!["wrist"]!["OnPlayerJoined"]!.GetValue<string>()).IsEqualTo("Everyone");
        await Assert.That(settings["channels"]!["wrist"]!["Location"]!.GetValue<string>()).IsEqualTo("On");
        await Assert.That(settings["desktopToast"]!.GetValue<string>()).IsEqualTo("Never");
        await Assert.That(settings["overlayToast"]!.GetValue<string>()).IsEqualTo("Game Running");
        await Assert.That(settings["dnd"]!["followStatus"]!.GetValue<bool>()).IsTrue();
    }

    [Test]
    public async Task Settings_are_saved_when_valid_and_refused_when_not()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);

        await SaveAsync(app, s => Scope(s, "GPS", "Friends", "webhook"));
        var saved = await SettingsAsync(app);
        await Assert.That(saved["stored"]!.GetValue<bool>()).IsTrue();
        await Assert.That(saved["settings"]!["channels"]!["webhook"]!["GPS"]!.GetValue<string>()).IsEqualTo("Friends");
        await Assert.That(saved["settings"]!["channels"]!["desktop"]!["GPS"]!.GetValue<string>()).IsEqualTo("Off");

        async Task RefusedAsync(Action<JsonObject> change, string says)
        {
            var settings = (await SettingsAsync(app))["settings"]!.AsObject();
            change(settings);
            var response = await app.Api.PutAsync(Path(app), JsonContent.Create(settings));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
            await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("NotificationSettings.Invalid");
            await Assert.That(problem.GetProperty("detail").GetString()!).Contains(says);
        }

        // GPS has no Everyone, a friend request no Friends: the original's options per kind.
        await RefusedAsync(s => s["channels"]!["desktop"]!["GPS"] = "Everyone", "not a scope of GPS");
        await RefusedAsync(s => s["channels"]!["webhook"]!["friendRequest"] = "Friends", "not a scope of friendRequest");
        await RefusedAsync(s => s["channels"]!["desktop"]!["Location"] = "On", "not a kind of the desktop channel");
        await RefusedAsync(s => s["channels"]!["desktop"]!["Nonsense"] = "On", "not a kind");
        await RefusedAsync(s => s["channels"]!["pager"] = new JsonObject(), "not a channel");
        await RefusedAsync(s => s["favoriteGroups"] = new JsonObject { ["pager"] = new JsonArray() }, "not a channel");
        await RefusedAsync(s => s["favoriteGroups"] = new JsonObject { ["desktop"] = new JsonArray("Close") }, "not a favorite friend group");
        await RefusedAsync(s => s["desktopToast"] = "Sometimes", "desktopToast");
        await RefusedAsync(s => s["notificationOpacity"] = 140, "notificationOpacity");
        await RefusedAsync(s => s["notificationPosition"] = "upstairs", "notificationPosition");

        // Nothing of a refused save was stored.
        await Assert.That((await SettingsAsync(app))["settings"]!["channels"]!["desktop"]!["GPS"]!.GetValue<string>()).IsEqualTo("Off");
        var unknown = await app.Api.GetAsync("/1/accounts/usr_nobody/notification-settings");
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task A_browsers_settings_are_imported_once_and_never_replace_what_is_stored()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        var first = new { noty = new Dictionary<string, string> { ["Online"] = "Friends", ["boop"] = "On" }, wrist = new Dictionary<string, string> { ["Location"] = "Off" }, settings = new { desktopToast = "Always", hidePrivateFromFeed = true } };
        var second = new { noty = new Dictionary<string, string> { ["Online"] = "Off" }, wrist = new Dictionary<string, string>(), settings = new { desktopToast = "Never" } };

        var imported = await app.Api.PostAsJsonAsync(Path(app, "/import"), first);
        await VrcxScenario.EnsureSuccessAsync(imported, "import");
        var again = await app.Api.PostAsJsonAsync(Path(app, "/import"), second);
        await VrcxScenario.EnsureSuccessAsync(again, "second import");

        foreach (var view in new[] { JsonNode.Parse(await imported.Content.ReadAsStringAsync())!, JsonNode.Parse(await again.Content.ReadAsStringAsync())!, await SettingsAsync(app) })
        {
            await Assert.That(view["stored"]!.GetValue<bool>()).IsTrue();
            var settings = view["settings"]!;
            // The original's one noty column becomes every channel but the wrist.
            await Assert.That(settings["channels"]!["desktop"]!["Online"]!.GetValue<string>()).IsEqualTo("Friends");
            await Assert.That(settings["channels"]!["webhook"]!["Online"]!.GetValue<string>()).IsEqualTo("Friends");
            await Assert.That(settings["channels"]!["tts"]!["boop"]!.GetValue<string>()).IsEqualTo("Friends");
            await Assert.That(settings["channels"]!["wrist"]!["Location"]!.GetValue<string>()).IsEqualTo("Off");
            await Assert.That(settings["channels"]!["wrist"]!["Online"]!.GetValue<string>()).IsEqualTo("Friends");
            await Assert.That(settings["desktopToast"]!.GetValue<string>()).IsEqualTo("Always");
            await Assert.That(settings["hidePrivateFromFeed"]!.GetValue<bool>()).IsTrue();
        }

        // Nor does an import replace settings that were saved on the server.
        await using var other = await VrcxScenario.StartAsync();
        await LoginAsync(other);
        await SaveAsync(other, s => Scope(s, "Online", "VIP"));
        await VrcxScenario.EnsureSuccessAsync(await other.Api.PostAsJsonAsync(Path(other, "/import"), first), "import over saved");
        await Assert.That((await SettingsAsync(other))["settings"]!["channels"]!["desktop"]!["Online"]!.GetValue<string>()).IsEqualTo("VIP");
        var unknown = await app.Api.PostAsJsonAsync("/1/accounts/usr_nobody/notification-settings/import", first);
        await Assert.That(unknown.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test, Regressions.Issue(88)]
    public async Task Issue_88_a_friend_coming_online_is_toasted_on_the_pc_with_no_browser_connected()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        app.Vrchat.World("wrld_n0", "The Lounge");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Online", "Friends"));
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);
        var callsBefore = app.Vrchat.Calls.Count;

        await app.Pipeline.FriendOnlineAsync(alice, Here);
        var routed = await RouteAsync(app, pc);

        var shown = await pc.NextNotificationAsync();
        await Assert.That(shown.Title).IsEqualTo("Alice");
        await Assert.That(shown.Body).StartsWith("has logged in");
        await Assert.That(shown.OverlayText).StartsWith("Alice has logged in");
        await Assert.That((shown.Desktop, shown.Xsoverlay, shown.OvrtoolkitHud, shown.OvrtoolkitWrist, shown.SteamvrOverlay)).IsEqualTo((true, true, true, false, true));
        await Assert.That((shown.Timeout, shown.Opacity, shown.Position)).IsEqualTo((3u, 1.0, "topCenter"));
        await Assert.That(routed.Single().Channels).Contains("desktop");
        // The router reads what is stored: VRChat is not asked for anything.
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(callsBefore);
    }

    [Test, Regressions.Issue(136)]
    public async Task Issue_136_an_invite_reaches_the_desktop_while_the_game_is_closed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "invite", "Friends", "desktop"));
        await using var pc = await ConnectPcAsync(app, running: false);
        await RouteAsync(app, pc);

        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Details(new JsonObject { ["worldId"] = Here, ["worldName"] = "The Lounge" })));
        await RouteAsync(app, pc);
        var shown = await pc.NextNotificationAsync();
        await Assert.That(shown.Desktop).IsTrue();
        await Assert.That(shown.Body).StartsWith("has invited you to The Lounge");
    }

    [Test, Regressions.Issue(1174)]
    public async Task Issue_1174_a_friend_coming_online_reaches_the_webhook()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Online", "Friends", "webhook"));
        await SaveWebhookAsync(app);

        await app.Pipeline.FriendOnlineAsync(alice, Here);
        await app.Jobs.NotificationsAsync();
        var sent = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        await Assert.That(sent.Json.GetProperty("title").GetString()).IsEqualTo("Alice");
        await Assert.That(sent.Json.GetProperty("text").GetString()).StartsWith("has logged in");
    }

    [Test, Regressions.Issue(255)]
    public async Task Issue_255_online_alerts_can_be_limited_to_favorite_friends()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        app.Vrchat.Favorite("friend", bob.Id, "group_0");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Online", "VIP"));
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);

        await app.Pipeline.FriendOnlineAsync(alice, Here);
        await Assert.That((await RouteAsync(app, pc)).SelectMany(r => r.Channels)).DoesNotContain("desktop");
        await app.Pipeline.FriendOnlineAsync(bob, Here);
        await RouteAsync(app, pc);
        var shown = await pc.NextNotificationAsync();
        await Assert.That((shown.Desktop, shown.Title)).IsEqualTo((true, "Bob"));
        await Assert.That(shown.Body).StartsWith("has logged in");
    }

    [Test]
    public async Task The_scope_and_the_when_to_show_condition_decide_what_reaches_the_pc()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        app.Vrchat.Favorite("friend", bob.Id, "group_0");
        await LoginAsync(app);
        // Favorites only, and only while the game runs.
        await SaveAsync(app, s =>
        {
            Scope(s, "Online", "VIP");
            s["desktopToast"] = "Game Running";
            s["overlayToast"] = "Never";
        });
        await using var pc = await ConnectPcAsync(app, running: false);

        await app.Pipeline.FriendOnlineAsync(bob, Here);
        await Assert.That((await RouteAsync(app, pc)).SelectMany(r => r.Channels)).DoesNotContain("desktop");

        await pc.GameRunningAsync(true);
        await app.Pipeline.FriendOnlineAsync(alice, Here);
        await Assert.That((await RouteAsync(app, pc)).SelectMany(r => r.Channels)).DoesNotContain("desktop");

        await app.Pipeline.FriendOfflineAsync(bob);
        app.Time.Advance(VRCX.Common.Services.Ingestion.PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await app.Jobs.SweepPendingPresenceAsync();
        await RouteAsync(app, pc);
        // Offline keeps the original's default scope for a favorite.
        var shown = await pc.NextNotificationAsync();
        await Assert.That((shown.Title, shown.Body)).IsEqualTo(("Bob", "has logged out"));
        await Assert.That((shown.Desktop, shown.Xsoverlay, shown.SteamvrOverlay)).IsEqualTo((true, false, false));
    }

    [Test]
    public async Task Players_joining_reach_the_wrist_feed_and_are_not_toasted_right_after_entering()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "OnPlayerJoined", "Everyone"));
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);
        var callsBefore = app.Vrchat.Calls.Count;

        // The people already there are logged as joins right after the account's own.
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"), GameLog.PlayerJoined("Me", app.AccountId), GameLog.PlayerJoined("Alice", alice.Id), GameLog.PlayerJoined("Stranger", "usr_stranger"));
        var arriving = await RouteAsync(app, pc);

        await Assert.That(arriving.SelectMany(r => r.Channels).Distinct().ToArray()).IsEquivalentTo(new[] { "wrist" });
        var feed = pc.Received.Where(m => m.Action?.UpdateWristFeed is not null).Select(m => m.Action.UpdateWristFeed).Last();
        await Assert.That(feed.Rows.Select(r => (r.Name, r.Text)).ToArray()).IsEquivalentTo(new[] { ("Stranger", "has joined"), ("Alice", "has joined"), ("", "The Lounge public") });
        await Assert.That(feed.Rows.Single(r => r.Name == "Alice").Friend).IsTrue();
        await Assert.That(feed.Rows.Single(r => r.Name == "Stranger").Friend).IsFalse();
        // Two others in the instance, one of them a friend.
        await Assert.That(feed.Status).IsEqualTo("2 (1)");
        await Assert.That(feed.LocationSinceMs).IsGreaterThan(0UL);
        await Assert.That((feed.Minimal, feed.TimerLabel)).IsEqualTo((true, "Timer:"));

        // Half a minute on, a join is news.
        app.Time.Advance(TimeSpan.FromSeconds(31));
        await pc.SendLogAsync(GameLog.PlayerJoined("Latecomer", "usr_late"));
        var later = await RouteAsync(app, pc);
        var shown = await pc.NextNotificationAsync();
        await Assert.That((shown.Title, shown.Body, shown.Desktop)).IsEqualTo(("Latecomer", "has joined", true));
        await Assert.That(later.Single().Channels).Contains("wrist");
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(callsBefore);
    }

    // Users who had blocked or muted someone were never told when that player joined them: the
    // moderation was matched by who made it instead of who it is against.
    [Test, Regressions.Pr(1723)]
    public async Task Pr_1723_a_blocked_or_muted_player_coming_is_its_own_notification()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_troll", "Troll");
        app.Vrchat.User("usr_loud", "Loud");
        app.Vrchat.User("usr_shy", "Shy");
        await LoginAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("moderations/usr_troll/block"), null), "block");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("moderations/usr_loud/mute"), null), "mute");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("moderations/usr_shy/interactOff"), null), "interact off");
        await SaveAsync(app, s =>
        {
            Scope(s, "BlockedOnPlayerJoined", "Everyone");
            Scope(s, "MutedOnPlayerJoined", "Everyone");
        });
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"), GameLog.PlayerJoined("Me", app.AccountId));
        await RouteAsync(app, pc);

        // The original's moderationAgainstCheck: only a block or a mute makes a join news of its own.
        app.Time.Advance(TimeSpan.FromSeconds(31));
        await pc.SendLogAsync(GameLog.PlayerJoined("Troll", "usr_troll"), GameLog.PlayerJoined("Loud", "usr_loud"), GameLog.PlayerJoined("Shy", "usr_shy"));
        var routed = await RouteAsync(app, pc);

        await Assert.That(routed.Select(r => r.Kind).Where(k => k != "OnPlayerJoined").Order().ToArray())
            .IsEquivalentTo(new[] { "BlockedOnPlayerJoined", "MutedOnPlayerJoined" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test, Regressions.Issue(26)]
    public async Task Issue_26_the_wrist_feed_keeps_25_rows_pins_travelling_friends_and_is_drawn_as_the_settings_say()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        var club = app.Vrchat.World("wrld_n1", "The Club");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            s["wrist"]!["background"] = true;
            s["wrist"]!["minimal"] = false;
            s["wrist"]!["cpuUsage"] = true;
            s["wrist"]!["hour12"] = true;
        });
        await using var pc = await ConnectPcAsync(app);
        WristFeed Last() => pc.Received.Where(m => m.Action?.UpdateWristFeed is not null).Select(m => m.Action.UpdateWristFeed).Last();

        // With an overlay to draw it, the feed is sent before anything happened: its bottom bar.
        await RouteAsync(app, pc);
        var empty = await pc.NextWristFeedAsync();
        await Assert.That((empty.Rows.Count, empty.Background, empty.Minimal, empty.CpuUsage, empty.Hour12, empty.Status)).IsEqualTo((0, true, false, true, true, ""));

        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"));
        await pc.SendLogAsync(Enumerable.Range(0, 30).Select(i => GameLog.PlayerJoined($"Guest {i}", $"usr_guest{i:D2}")).ToArray());
        await RouteAsync(app, pc);
        var full = Last();
        await Assert.That(full.Rows.Count).IsEqualTo(NotificationRouter.WristMaxRows);
        // Newest first, and the oldest fell off.
        await Assert.That((full.Rows[0].Name, full.Rows[0].Text)).IsEqualTo(("Guest 29", "has joined"));
        await Assert.That(full.Rows.Any(r => r.Name == "Guest 0")).IsFalse();
        await Assert.That(full.Rows[0].Time).Matches("^(0[1-9]|1[0-2]):[0-5][0-9] (AM|PM)$");
        await Assert.That(full.Status).IsEqualTo("30");

        // A friend on the way here, and one on the way elsewhere, are pinned on top until they arrive.
        await app.Pipeline.FriendOnlineAsync(alice, "private");
        await app.Pipeline.FriendOnlineAsync(bob, "private");
        await app.Pipeline.FriendLocationAsync(alice, "traveling", travelingTo: Here);
        await app.Pipeline.FriendLocationAsync(bob, "traveling", club, travelingTo: "wrld_n1:7~region(eu)");
        await RouteAsync(app, pc);
        var pinned = Last();
        var traveling = pinned.Rows.First(r => r.Name == "Bob");
        await Assert.That((traveling.Kind, traveling.Traveling, traveling.ShortName, traveling.ShortText)).IsEqualTo(("GPS", true, "Bob", "The Club public"));
        await Assert.That((traveling.Location, traveling.Region, traveling.Strict)).IsEqualTo(("The Club public", "eu", false));
        await Assert.That(pinned.Rows.First(r => r.Name == "Alice").Region).IsEqualTo("");
        await Assert.That(pinned.Rows.Take(2).Select(r => (r.Name, r.Text)).ToArray()).IsEquivalentTo(new[] { ("Bob", "is traveling to The Club public"), ("Alice", "is joining") });
        await Assert.That(pinned.Rows.All(r => r.Name is "Alice" or "Bob" ? r.Friend : !r.Friend)).IsTrue();
        await Assert.That(pinned.Rows.Count).IsEqualTo(NotificationRouter.WristMaxRows);

        await pc.SendLogAsync(GameLog.PlayerJoined("Alice", alice.Id));
        await app.Pipeline.FriendLocationAsync(bob, "wrld_n1:7~region(eu)", club);
        await RouteAsync(app, pc);
        var arrived = Last();
        await Assert.That(arrived.Rows.Count(r => r.Text is "is joining" or "is traveling to The Club public")).IsEqualTo(0);
        await Assert.That(arrived.Rows.Select(r => (r.Name, r.Text))).Contains(("Alice", "has joined"));
        await Assert.That(arrived.Rows.Select(r => (r.Name, r.Text))).Contains(("Bob", "is in The Club public"));
        await Assert.That(arrived.Status).IsEqualTo("31 (1)");
    }

    [Test]
    public async Task A_log_read_late_is_not_news()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "OnPlayerJoined", "Everyone"));
        await using var pc = await ConnectPcAsync(app);
        var then = app.Time.GetUtcNow().AddMinutes(-10);

        // Lines from ten minutes ago, as an agent that was offline ships them.
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge").At(then), GameLog.PlayerJoined("Old", "usr_old").At(then.AddMinutes(1)));
        var routed = await RouteAsync(app, pc);

        await Assert.That(routed.SelectMany(r => r.Channels).Distinct().ToArray()).IsEquivalentTo(new[] { "wrist" });
    }

    [Test]
    public async Task A_notification_goes_to_the_webhook_when_the_webhook_carries_them()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        // No toast anywhere: only the webhook's own column.
        await SaveAsync(app, s =>
        {
            Scope(s, "invite", "Off");
            Scope(s, "invite", "Friends", "webhook");
        });
        await SaveWebhookAsync(app, feedNotifications: false);
        var callsBefore = app.Vrchat.Calls.Count;

        // The webhook is saved but does not carry notifications yet.
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Message("first").Details(new JsonObject { ["worldId"] = Here, ["worldName"] = "The Lounge" })));
        await Assert.That(await app.Jobs.NotificationsAsync()).IsEmpty();
        await app.Webhooks.AssertNoneAsync(r => r.Event == NotificationWebhookQueue.SingleEvent, TimeSpan.FromMilliseconds(300));

        await SaveWebhookAsync(app, feedNotifications: true);
        var view = await app.GetJsonAsync(app.AccountPath("webhook"));
        await Assert.That((view.GetProperty("feedNotifications").GetBoolean(), view.GetProperty("sessionAlerts").GetBoolean())).IsEqualTo((true, true));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Details(new JsonObject { ["worldId"] = Here, ["worldName"] = "The Lounge", ["inviteMessage"] = "come over" })));
        var routed = await app.Jobs.NotificationsAsync();

        var sent = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        await Assert.That(sent.Json.GetProperty("title").GetString()).IsEqualTo("Alice");
        await Assert.That(sent.Json.GetProperty("text").GetString()).IsEqualTo("has invited you to The Lounge public , come over");
        await Assert.That(sent.Json.GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("value").GetString()).ToArray()).Contains("invite");
        await Assert.That(routed.Single().Channels.ToArray()).IsEquivalentTo(new[] { "webhook" });
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(callsBefore);
    }

    // With no page open, a departure should reach the configured receiver.
    [Test, Regressions.Issue(736)]
    public async Task Issue_736_a_player_leaving_reaches_the_webhook()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "OnPlayerJoined", "Off");
            Scope(s, "OnPlayerLeft", "Everyone", "webhook");
        });
        await SaveWebhookAsync(app);
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"), GameLog.PlayerJoined("Guest", "usr_guest"));
        await RouteAsync(app, pc);
        app.Time.Advance(TimeSpan.FromSeconds(31));
        await pc.SendLogAsync(GameLog.PlayerLeft("Guest", "usr_guest"));
        await RouteAsync(app, pc);
        var sent = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        await Assert.That(sent.Json.GetProperty("text").GetString()).Contains("has left");
    }

    [Test]
    public async Task A_burst_of_joins_is_one_post_to_the_webhook()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "OnPlayerJoined", "Off");
            Scope(s, "OnPlayerJoined", "Everyone", "webhook");
        });
        await SaveWebhookAsync(app);
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"));
        app.Time.Advance(TimeSpan.FromSeconds(31));

        await pc.SendLogAsync(Enumerable.Range(0, 80).Select(i => GameLog.PlayerJoined($"Guest {i}", $"usr_guest{i:D2}")).ToArray());
        await RouteAsync(app, pc);

        var sent = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.CoalescedEvent);
        await Assert.That(sent.Json.GetProperty("title").GetString()).IsEqualTo("80 notifications");
        var lines = sent.Json.GetProperty("text").GetString()!.Split('\n');
        await Assert.That(lines.Length).IsEqualTo(NotificationWebhookQueue.MaxLines + 1);
        await Assert.That(lines[0]).IsEqualTo("Guest 0 has joined");
        await Assert.That(lines[^1]).IsEqualTo("and 60 more");
        // The rest of the burst is not posted behind it.
        await app.Webhooks.AssertNoneAsync(r => r != sent && r.Event is NotificationWebhookQueue.CoalescedEvent or NotificationWebhookQueue.SingleEvent, TimeSpan.FromMilliseconds(500));
    }

    [Test]
    public async Task A_test_previews_the_exact_recipients_and_a_slow_post_does_not_hold_up_the_other()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Event", "On", "webhook"));
        await SaveWebhookAsync(app);
        var path = app.AccountPath("webhooks");
        async Task<Guid> AddAsync(string name, string kind)
        {
            var response = await app.Api.PostAsJsonAsync(path, new { name, url = $"https://{name}.test/secret", enabled = true,
                format = "plain", feedNotifications = true, eventKinds = new[] { kind } });
            await VrcxScenario.EnsureSuccessAsync(response, "create destination");
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }
        await AddAsync("private", "invite");
        var preview = await app.GetJsonAsync(Path(app, "/test-webhooks"));
        await Assert.That(preview.GetProperty("destinations").GetArrayLength()).IsEqualTo(1);
        var second = await AddAsync("other", "Event");
        async Task<string[]> SendAsync(JsonElement plan)
        {
            var result = await app.Api.PostAsync(Path(app, "/test?selection=" + plan.GetProperty("selection").GetString()), null);
            await VrcxScenario.EnsureSuccessAsync(result, "send test");
            return (await result.Content.ReadFromJsonAsync<RoutedNotification>())!.Channels.ToArray();
        }
        await Assert.That((await SendAsync(preview)).Contains("webhook")).IsFalse();
        preview = await app.GetJsonAsync(Path(app, "/test-webhooks"));
        await Assert.That(preview.GetProperty("destinations").GetArrayLength()).IsEqualTo(2);
        await Assert.That(preview.GetRawText()).DoesNotContain("/secret").And.DoesNotContain("private.test");
        using var release = new ManualResetEventSlim();
        app.Webhooks.AnswerNext(_ =>
        {
            release.Wait(TimeSpan.FromSeconds(20));
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        try
        {
            await Assert.That((await SendAsync(preview)).Count(c => c == "webhook")).IsEqualTo(1);
            await app.Webhooks.WaitForAsync(r => r.Url.Host == "other.test");
            await app.Webhooks.WaitForAsync(r => r.Url.Host == "hooks.test");
            await Assert.That(app.Webhooks.Received.Count).IsEqualTo(2);
        }
        finally { release.Set(); }

        var service = app.Services.GetRequiredService<AccountWebhooks>();
        var old = (await service.CarryingFeedNotificationsAsync([app.AccountId!], default))[app.AccountId!].Single(d => d.Id == second);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync($"{path}/{second}",
            new { name = "other", enabled = true, feedNotifications = true, eventKinds = Array.Empty<string>() }), "narrow filters");
        var message = NotificationWebhookQueue.Message("Me", [new("Event", "Test", "", "", app.Time.GetUtcNow())], 0);
        await Assert.That(await service.DeliverFeedAsync(old, message, default)).IsNull();
        var legacy = (await service.CarryingFeedNotificationsAsync([app.AccountId!], default))[app.AccountId!].Single(d => d.Name == "Default");
        legacy = legacy with { AccountFilters = FeedDestination.Filters(NotificationKinds.Defaults()) };
        await SaveAsync(app, s => Scope(s, "Event", "Off", "webhook"));
        await Assert.That(await service.DeliverFeedAsync(legacy, message, default)).IsNull();
        await Assert.That((await app.GetJsonAsync(Path(app, "/test-webhooks"))).GetProperty("destinations").GetArrayLength()).IsEqualTo(0);
    }

    [Test]
    public async Task A_queued_notification_cannot_follow_a_webhook_to_another_recipient()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveWebhookAsync(app);
        var hooks = app.Services.GetRequiredService<AccountWebhooks>();
        var id = app.AccountId!;
        async Task<FeedDestination> DestinationAsync() => (await hooks.CarryingFeedNotificationsAsync([id], default))[id].Single();
        async Task EditAsync(string? url, bool feed = true) => await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PutAsJsonAsync(app.AccountPath("webhook"), new { enabled = true, format = "plain", url, feedNotifications = feed, sessionAlerts = false }), "edit webhook");
        var original = await DestinationAsync();
        var invite = new QueuedWebhookNotification("invite", "Private invite", "old recipient", "private", app.Time.GetUtcNow());
        var message = NotificationWebhookQueue.Message("Me", [invite], 0);
        await EditAsync(null);
        await Assert.That(await DestinationAsync()).IsEqualTo(original);
        await EditAsync(null, feed: false);
        await Assert.That(await hooks.DeliverFeedAsync(original, message, default)).IsNull();
        await EditAsync("");
        await Assert.That(await hooks.DeliverFeedAsync(original, message, default)).IsNull();

        // Same masked host and path prefix, different receiver. A dequeued batch must
        // still be checked even when no later enqueue has superseded it.
        var replacement = WebhookUrl.Replace("notify-token-AbCd", "replacement");
        await EditAsync(replacement);
        await Assert.That(await hooks.DeliverFeedAsync(original, message, default)).IsNull();
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(0);

        var queue = app.Services.GetRequiredService<NotificationWebhookQueue>();
        queue.Spacing = TimeSpan.FromMilliseconds(500);
        var current = await DestinationAsync();
        var fresh = new QueuedWebhookNotification("Online", "Online", "new recipient", "online", app.Time.GetUtcNow());
        queue.Enqueue(original, "Me", Enumerable.Repeat(invite, NotificationWebhookQueue.MaxLines + 1).ToArray());
        queue.Enqueue(current, "Me", [fresh]);
        var post = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        await Assert.That(post.Url.AbsoluteUri).IsEqualTo(replacement);
        await Assert.That(post.Json.GetProperty("title").GetString()).IsEqualTo("Online");
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(1);
    }

    // Both the duration and placement of an overlay must follow the saved preferences.
    [Test, Regressions.Issue(9), Regressions.Issue(90), Regressions.Pr(95), Regressions.Pr(104), Regressions.Pr(108)]
    public async Task Issue_9_an_overlay_receives_the_saved_timeout_position_and_theme()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        async Task<string[]> TestAsync()
        {
            var response = await app.Api.PostAsync(Path(app, "/test"), null);
            await VrcxScenario.EnsureSuccessAsync(response, "test notification");
            return (await response.Content.ReadFromJsonAsync<RoutedNotification>())!.Channels.ToArray();
        }

        await SaveAsync(app, s => Scope(s, "Event", "Off"));
        await Assert.That(await TestAsync()).IsEmpty();
        await SaveAsync(app, s =>
        {
            Scope(s, "Event", "On", "overlay", "webhook");
            s["notificationTimeout"] = 5000;
            s["notificationPosition"] = "bottomRight";
            s["overlayDark"] = false;
            s["xsNotifications"] = false;
        });
        await Assert.That(await TestAsync()).IsEmpty();
        await SaveWebhookAsync(app);
        await Assert.That(await TestAsync()).IsEquivalentTo(new[] { "webhook" });
        await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);
        await Assert.That(await TestAsync()).IsEquivalentTo(new[] { "webhook", "overlay" });
        var shown = await pc.NextNotificationAsync();
        await Assert.That((shown.Position, shown.Dark)).IsEqualTo(("bottomRight", false));
        await Assert.That((shown.SteamvrOverlay, shown.Xsoverlay, shown.Timeout)).IsEqualTo((true, false, 5u));
    }

    [Test]
    public async Task Posts_to_a_webhook_are_spaced_and_what_arrives_meanwhile_is_coalesced()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveWebhookAsync(app);
        var queue = app.Services.GetRequiredService<NotificationWebhookQueue>();
        var destination = (await app.Services.GetRequiredService<AccountWebhooks>()
            .CarryingFeedNotificationsAsync([app.AccountId!], default))[app.AccountId!].Single();
        queue.Spacing = TimeSpan.FromMilliseconds(600);
        var at = app.Time.GetUtcNow();
        QueuedWebhookNotification One(int i) => new("OnPlayerJoined", $"Guest {i}", "has joined", $"Guest {i} has joined", at);

        queue.Enqueue(destination, "Me", [One(0)]);
        var first = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        // Three more while the spacing holds the next post back: they leave together.
        queue.Enqueue(destination, "Me", [One(1)]);
        queue.Enqueue(destination, "Me", [One(2), One(3)]);
        var second = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.CoalescedEvent);

        await Assert.That(second.Json.GetProperty("text").GetString()).IsEqualTo("Guest 1 has joined\nGuest 2 has joined\nGuest 3 has joined");
        // The spacing is between the starts of two posts; the receiver sees each a little after it started.
        await Assert.That(second.ReceivedAt - first.ReceivedAt).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300));
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(2);
    }

    [Test, Regressions.Issue(55)]
    public async Task Issue_55_an_open_page_is_sent_the_toast_and_the_speech_the_server_decided()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "Online", "Friends");
            s["browserToast"] = "Always";
            s["notificationTts"] = "Always";
            s["desktopToast"] = "Never";
        });
        await using var live = await app.ConnectLiveAsync();

        await app.Pipeline.FriendOnlineAsync(alice, "private");
        await app.Jobs.NotificationsAsync();

        var shown = await live.WaitForAsync<BrowserNotification>();
        await Assert.That((shown.AccountId, shown.Kind, shown.Title, shown.Body)).IsEqualTo((app.AccountId!, "Online", "Alice", "has logged in"));
        await Assert.That((shown.Toast, shown.Speech, shown.Chime)).IsEqualTo((true, "Alice has logged in", false));

        // Speech without a toast when only the speech channel lets it through.
        await SaveAsync(app, s =>
        {
            Scope(s, "Offline", "Friends");
            s["browserToast"] = "Never";
            s["desktopToast"] = "Never";
        });
        await app.Pipeline.FriendOfflineAsync(alice);
        app.Time.Advance(VRCX.Common.Services.Ingestion.PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await app.Jobs.SweepPendingPresenceAsync();
        await app.Jobs.NotificationsAsync();
        var spoken = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "Offline");
        await Assert.That((spoken.Toast, spoken.Speech)).IsEqualTo((false, "Alice has logged out"));
    }

    [Test, Regressions.Issue(1970)]
    public async Task Issue_1970_a_friends_bio_change_is_announced_once_its_kind_is_on_and_is_off_by_default()
    {
        // Upstream 8be7d6ce: the original notifies of a friend's Bio feed entry, Off in every column until picked.
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice", u => u.Bio("old bio"));
        await LoginAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "first load");
        await app.Jobs.NotificationsAsync();
        await SaveAsync(app, s => s["browserToast"] = "Always");
        await using var live = await app.ConnectLiveAsync();

        alice.Bio("second bio");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "second load");
        var quiet = await app.Jobs.NotificationsAsync();
        await Assert.That(quiet.Any(r => r.Kind == "Bio")).IsFalse();
        await live.AssertNoneAsync<BrowserNotification>();

        await SaveAsync(app, s =>
        {
            Scope(s, "Bio", "Friends");
            s["browserToast"] = "Always";
        });
        alice.Bio("third bio");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "third load");
        var routed = await app.Jobs.NotificationsAsync();

        var shown = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "Bio");
        await Assert.That((shown.Title, shown.Body, shown.Toast)).IsEqualTo(("Alice", "updated their bio", true));
        await Assert.That(routed.Single(r => r.Kind == "Bio").Channels).Contains("wrist");

        // Favorites leaves out a friend who is not one.
        await SaveAsync(app, s => Scope(s, "Bio", "VIP"));
        alice.Bio("fourth bio");
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath($"friends/{alice.Id}/load"), null), "fourth load");
        await Assert.That((await app.Jobs.NotificationsAsync()).Any(r => r.Kind == "Bio")).IsFalse();
    }

    [Test]
    public async Task Do_not_disturb_silences_everything_but_the_wrist_and_ends_when_the_game_starts()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "Online", "Friends");
            s["browserToast"] = "Always";
            s["dnd"]!["endOnGameStart"] = true;
        });
        await SaveWebhookAsync(app);
        await using var pc = await ConnectPcAsync(app, running: false);
        await using var live = await app.ConnectLiveAsync();
        await RouteAsync(app, pc);

        var refused = await app.Api.PostAsJsonAsync(Path(app, "/do-not-disturb"), new { duration = "forever" });
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var on = await app.Api.PostAsJsonAsync(Path(app, "/do-not-disturb"), new { duration = "1h" });
        await VrcxScenario.EnsureSuccessAsync(on, "do not disturb");
        var view = await SettingsAsync(app);
        await Assert.That(view["doNotDisturb"]!.GetValue<bool>()).IsTrue();
        await Assert.That(view["settings"]!["dnd"]!["until"]!.GetValue<DateTimeOffset>()).IsEqualTo(app.Time.GetUtcNow().AddHours(1)).Within(TimeSpan.FromMinutes(1));
        // A save of the settings does not turn it off.
        await SaveAsync(app);
        await Assert.That((await SettingsAsync(app))["doNotDisturb"]!.GetValue<bool>()).IsTrue();

        await app.Pipeline.FriendOnlineAsync(alice, "private");
        var silenced = await RouteAsync(app, pc);

        await Assert.That(silenced.Single().Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });
        await live.AssertNoneAsync<BrowserNotification>();
        await app.Webhooks.AssertNoneAsync(r => r.Event == NotificationWebhookQueue.SingleEvent, TimeSpan.FromMilliseconds(300));
        await Assert.That(pc.Received.Any(m => m.Action?.ShowNotification is not null)).IsFalse();

        // The test button is the user asking to see one: it shows through Do Not Disturb.
        var test = await app.Api.PostAsync(Path(app, "/test"), null);
        await VrcxScenario.EnsureSuccessAsync(test, "test notification");
        await Assert.That((await pc.NextNotificationAsync()).Body).IsEqualTo("Test notification.");

        await pc.GameRunningAsync(true);
        await RouteAsync(app, pc);
        await Assert.That((await SettingsAsync(app))["doNotDisturb"]!.GetValue<bool>()).IsFalse();

        await app.Pipeline.FriendOnlineAsync(bob, "private");
        var heard = await RouteAsync(app, pc);
        await Assert.That(heard.Single(r => r.Kind == "Online").Channels).Contains("desktop");
        await Assert.That((await pc.NextNotificationAsync(n => n.Title == "Bob")).Body).IsEqualTo("has logged in");
        await Assert.That((await live.WaitForAsync<BrowserNotification>(n => n.Title == "Bob")).Kind).IsEqualTo("Online");
        var posted = await app.Webhooks.WaitForAsync(r => r.Event == NotificationWebhookQueue.SingleEvent && r.Json.GetProperty("title").GetString() == "Bob");
        await Assert.That(posted.Json.GetProperty("text").GetString()).IsEqualTo("has logged in");
    }

    [Test]
    [Arguments("3h")]
    [Arguments("untilOff")]
    public async Task Do_not_disturb_stays_on_for_its_time_and_is_turned_off_by_hand(string duration)
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Online", "Friends"));
        await using var pc = await ConnectPcAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(Path(app, "/do-not-disturb"), new { duration }), "do not disturb");

        // The game was running when it was turned on: only a later start would end it.
        await app.Pipeline.FriendOnlineAsync(alice, "private");
        await Assert.That((await RouteAsync(app, pc)).SelectMany(r => r.Channels)).DoesNotContain("desktop");
        await Assert.That((await SettingsAsync(app))["doNotDisturb"]!.GetValue<bool>()).IsTrue();

        if (duration == "3h")
        {
            app.Time.Advance(TimeSpan.FromHours(3) + TimeSpan.FromSeconds(1));
            await Assert.That((await SettingsAsync(app))["doNotDisturb"]!.GetValue<bool>()).IsFalse();
        }
        else
        {
            app.Time.Advance(TimeSpan.FromDays(2));
            await Assert.That((await SettingsAsync(app))["doNotDisturb"]!.GetValue<bool>()).IsTrue();
            await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(Path(app, "/do-not-disturb"), new { duration = "off" }), "do not disturb off");
            await Assert.That((await SettingsAsync(app))["doNotDisturb"]!.GetValue<bool>()).IsFalse();
        }
    }

    [Test]
    public async Task A_browser_owns_audio_until_it_leaves_and_its_dot_reaches_only_the_assigned_pc()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "Event", "On", "alarm");
            s["notificationAlarmVolume"] = 42;
            s["desktopVoice"] = "Test voice";
            s["notificationAlarmSound"] = "alarm.wav";
            s["desktopAlarmPcm"] = "AQIDBA==";
            s["notificationAlarmRepeat"] = true;
            s["notificationTts"] = "Always";
        });
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"), GameLog.Location(Here, "Lounge"));
        await app.Jobs.NotificationsAsync();

        async Task<ShowNotification> Deliver(string text)
        {
            app.Time.Advance(TimeSpan.FromSeconds(5));
            await pc.SendLogAsync(GameLog.Event(text));
            await RouteAsync(app, pc);
            return pc.Received.Select(m => m.Action?.ShowNotification).Last(n => n?.Body.Contains(text) == true)!;
        }

        await using var other = await app.ConnectLiveAsync();
        await other.SendAsync(new ClientMessage { BrowserDelivery = new BrowserDelivery { AccountId = "usr_other", Audio = true, TrayDot = true } });
        await other.PingAsync();
        var native = await Deliver("VideoError: native");
        await Assert.That(pc.Received.Any(m => m.Action?.TrayDot == true)).IsFalse();
        await Assert.That(native.Speech).Contains("native");
        var read = (await SettingsAsync(app))["settings"]!;
        await Assert.That(read["hasDesktopAlarm"]!.GetValue<bool>()).IsTrue();
        await Assert.That(read["desktopAlarmPcm"] is null).IsTrue();
        read["desktopAlarmPcm"] = "AQ==";
        var invalid = await app.Api.PutAsync(Path(app), JsonContent.Create(read));
        await Assert.That(invalid.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        await Assert.That(native.Voice).IsEqualTo("Test voice");
        await Assert.That(native.RepeatAlarm).IsTrue();
        await Assert.That(native.AlarmPcm.ToBase64()).IsEqualTo("AQIDBA==");
        await Assert.That((native.Chime, native.AlarmVolume)).IsEqualTo((true, 42u));
        await using (var page = await app.ConnectLiveAsync())
        {
            await page.SendAsync(new ClientMessage { BrowserDelivery = new BrowserDelivery { AccountId = app.AccountId, Audio = true, TrayDot = true } });
            await page.PingAsync();
            var visual = await Deliver("VideoError: page");
            await Assert.That(visual.AlarmPcm.Length).IsEqualTo(0);
            await Assert.That(pc.Received.Any(m => m.Action?.StopAlarm == true)).IsTrue();
            await Assert.That((visual.Speech, visual.Chime)).IsEqualTo(("", false));
            var browser = await page.WaitForAsync<BrowserNotification>(n => n.Body.Contains("VideoError: page"));
            await Assert.That(browser.Chime).IsTrue();
            await Assert.That(browser.Speech).Contains("page");
            await Assert.That(pc.Received.Any(m => m.Action?.TrayDot == true)).IsTrue();
        }
        await pc.NextAsync(m => m.Action?.ActionCase == ClientAction.ActionOneofCase.TrayDot && !m.Action.TrayDot, what: "tray cleared");
        await SaveAsync(app, s => s["notificationAlarmSound"] = "");
        var again = await Deliver("VideoError: again");
        await Assert.That(again.Speech).Contains("again");
        await Assert.That(again.AlarmPcm.Length).IsEqualTo(0);
    }

    [Test, Regressions.Issue(1495)]
    public async Task Issue_1495_headless_badges_survive_reconnect_and_clear_independently()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        var owner = app.AccountId!;
        var clients = app.Services.GetRequiredService<VRCX.Common.Services.Live.DesktopClients>();
        var page = new BrowserDelivery { AccountId = owner, TrayEnabled = true, NotificationFilters = { "invite" } };
        await clients.SetPageAsync(this, page, default);
        await clients.SetPageAsync(this, null, default);
        var bus = app.Services.GetRequiredService<VRCX.Common.Services.Live.ILiveEventBus>();
        void Receive(string type) => bus.Publish(new ServerEvent { Notification = new NotificationReceived
            { OwnerUserId = owner, Type = type, Version = 2, NotificationId = type } });
        Receive("hidden");
        bus.Publish(VRCX.Common.Services.Live.LiveEvents.Friendship(owner, "usr_test", "Test", true, 1));
        await app.Jobs.NotificationsAsync();
        // A new server-side connection registry must recover the unread state from Redis.
        var restarted = new VRCX.Common.Services.Live.DesktopClients(bus, app.Services.GetRequiredService<StackExchange.Redis.IConnectionMultiplexer>());
        var restored = new List<bool>();
        var dots = new List<bool>();
        var hello = new ClientHello { ClientId = "test", Capabilities = { Capability.Tray } };
        var restoredPc = restarted.Attach(hello, (action, _) => { restored.Add(action.TrayDot); return Task.CompletedTask; });
        await restarted.SetOwnerAsync("test", restoredPc, owner, default);
        await Assert.That(restored.SequenceEqual([true])).IsTrue();
        var pc = clients.Attach(hello, (action, _) => { dots.Add(action.TrayDot); return Task.CompletedTask; });
        await clients.SetOwnerAsync("test", pc, owner, default);
        await Assert.That(dots.SequenceEqual([true])).IsTrue();
        page.FriendsOpen = true;
        await clients.SetPageAsync(this, page, default);
        await Assert.That(dots.SequenceEqual([true, false])).IsTrue();
        await clients.SetPageAsync(this, null, default);
        Receive("invite");
        await app.Jobs.NotificationsAsync();
        await clients.SetPageAsync(this, page, default);
        await Assert.That(dots.SequenceEqual([true, false, true])).IsTrue();
        page.MarkAllRead = true;
        await clients.SetPageAsync(this, page, default);
        await Assert.That(dots.SequenceEqual([true, false, true, false])).IsTrue();
        page.MarkAllRead = false;
        page.TrayEnabled = false;
        await clients.SetPageAsync(this, page, default);
        await clients.SetPageAsync(this, null, default);
        Receive("invite");
        await app.Jobs.NotificationsAsync();
        await Assert.That(dots.Count).IsEqualTo(4);
        page.TrayEnabled = true;
        await clients.SetPageAsync(this, page, default);
        await Assert.That(dots.SequenceEqual([true, false, true, false, true])).IsTrue();
    }

    [Test]
    public async Task The_alarm_sounds_in_an_open_page_for_the_kinds_its_filter_picks()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        // Every row of the alarm filter is Off until picked, as the original's defaults.
        var alarm = (await SettingsAsync(app))["settings"]!["channels"]!["alarm"]!.AsObject();
        await Assert.That(alarm.Select(row => row.Value!.GetValue<string>()).Distinct().ToArray()).IsEquivalentTo(new[] { "Off" });
        await SaveAsync(app, s =>
        {
            // Nothing else is to show a queued instance being ready: the alarm column decides alone.
            Scope(s, "group.queueReady", "Off");
            Scope(s, "group.queueReady", "On", "alarm");
            Scope(s, "invite", "Friends");
            s["browserToast"] = "Always";
            s["notificationAlarmVolume"] = 40;
            s["notificationAlarmSound"] = "ding.mp3";
            // Upstream #1979: Repeat Alarm goes to the page with the alarm it plays.
            s["notificationAlarmRepeat"] = true;
        });
        await using var live = await app.ConnectLiveAsync();
        var callsBefore = app.Vrchat.Calls.Count;

        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("group.queueReady", alice, n => n.Message("Your instance is ready")));
        var routed = await app.Jobs.NotificationsAsync();

        var sounded = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "group.queueReady");
        await Assert.That((sounded.Chime, sounded.Toast, sounded.Speech)).IsEqualTo((true, false, ""));
        await Assert.That((sounded.AlarmVolume, sounded.AlarmSound, sounded.AlarmRepeat)).IsEqualTo((40u, "ding.mp3", true));
        await Assert.That(routed.Single().Channels.ToArray()).IsEquivalentTo(new[] { "alarm" });

        // A kind the alarm filter leaves Off is toasted without it.
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Message("come over")));
        await app.Jobs.NotificationsAsync();
        var toasted = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "invite");
        await Assert.That((toasted.Toast, toasted.Chime, toasted.AlarmVolume, toasted.AlarmSound, toasted.AlarmRepeat)).IsEqualTo((true, false, 0u, "", false));
        // The Send Test Notification button does not sound it either, and VRChat was asked nothing.
        await SaveAsync(app, s =>
        {
            Scope(s, "Event", "On", "alarm");
            s["browserToast"] = "Always";
        });
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(Path(app, "/test"), null), "test notification");
        var test = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "Event");
        await Assert.That((test.Toast, test.Chime)).IsEqualTo((true, false));
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(callsBefore);
    }

    [Test]
    public async Task The_alarm_sounds_once_in_two_seconds_however_many_notifications_come()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "invite", "Off");
            Scope(s, "invite", "Friends", "alarm");
        });
        await using var live = await app.ConnectLiveAsync();
        int Sounded() => live.All<BrowserNotification>().Count(n => n.Chime);

        // Two in one batch: the second is within two seconds of the first.
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Message("one")));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", bob, n => n.Message("two")));
        var burst = await app.Jobs.NotificationsAsync();
        await live.WaitForAsync<BrowserNotification>(n => n.Chime);
        await live.PingAsync();
        await Assert.That(burst.Count(r => r.Channels.Contains("alarm"))).IsEqualTo(1);
        await Assert.That(Sounded()).IsEqualTo(1);

        // A second later, in another batch: still quiet.
        app.Time.Advance(TimeSpan.FromSeconds(1));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Message("three")));
        await Assert.That(await app.Jobs.NotificationsAsync()).IsEmpty();
        await live.PingAsync();
        await Assert.That(Sounded()).IsEqualTo(1);

        // Two seconds after it sounded, it sounds again.
        app.Time.Advance(TimeSpan.FromSeconds(1));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", bob, n => n.Message("four")));
        var later = await app.Jobs.NotificationsAsync();
        await Assert.That(later.Single().Channels.ToArray()).IsEquivalentTo(new[] { "alarm" });
        await live.WaitForAsync<BrowserNotification>(n => n.Chime && n.Title == "Bob");
        await Assert.That(Sounded()).IsEqualTo(2);
    }

    [Test]
    public async Task The_alarm_does_not_sound_for_what_is_over_a_minute_old()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "OnPlayerJoined", "Off");
            Scope(s, "OnPlayerJoined", "Everyone", "alarm");
        });
        await using var pc = await ConnectPcAsync(app);
        await using var live = await app.ConnectLiveAsync();
        await live.SendAsync(new ClientMessage { BrowserDelivery = new BrowserDelivery { AccountId = app.AccountId, Audio = true } });
        await live.PingAsync();
        var then = app.Time.GetUtcNow().AddMinutes(-10);

        // Lines from ten minutes ago, as an agent that was offline ships them.
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge").At(then), GameLog.PlayerJoined("Old", "usr_old").At(then.AddMinutes(1)));
        var late = await RouteAsync(app, pc);
        await Assert.That(late.SelectMany(r => r.Channels)).DoesNotContain("alarm");
        await live.AssertNoneAsync<BrowserNotification>();

        // A join logged now is news.
        await pc.SendLogAsync(GameLog.PlayerJoined("New", "usr_new"));
        var fresh = await RouteAsync(app, pc);
        await Assert.That(fresh.Single(r => r.Kind == "OnPlayerJoined").Channels.ToArray()).IsEquivalentTo(new[] { "alarm" });
        await Assert.That((await live.WaitForAsync<BrowserNotification>()).Chime).IsTrue();
    }

    [Test]
    public async Task The_alarm_sounds_through_a_busy_status_and_not_through_do_not_disturb()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "invite", "Friends");
            Scope(s, "invite", "Friends", "alarm");
            s["browserToast"] = "Always";
        });
        await using (var db = app.CreateDbContext())
        {
            // The account's own status of Do Not Disturb, which the settings follow by default.
            var me = db.Users.Single(u => u.Id == app.AccountId);
            me.Status = "busy";
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();

        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Message("one")));
        var busy = await app.Jobs.NotificationsAsync();

        // The original's playNoty shows nothing while busy; its playNotyAlarm sounds all the same.
        var sounded = await live.WaitForAsync<BrowserNotification>();
        await Assert.That((sounded.Chime, sounded.Toast, sounded.AlarmVolume)).IsEqualTo((true, false, 100u));
        await Assert.That(busy.Single().Channels.Order().ToArray()).IsEquivalentTo(new[] { "alarm", "wrist" });

        // Do Not Disturb turned on here is no sound at all.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(Path(app, "/do-not-disturb"), new { duration = "untilOff" }), "do not disturb");
        app.Time.Advance(TimeSpan.FromSeconds(5));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Message("two")));
        var silenced = await app.Jobs.NotificationsAsync();
        await Assert.That(silenced.Single().Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });
        await live.PingAsync();
        await Assert.That(live.All<BrowserNotification>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Settings_stored_with_the_queue_ready_alarm_switch_sound_the_alarm_for_a_queued_instance()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await using (var db = app.CreateDbContext())
        {
            // As an account saved them before the alarm filter: the switch on, and no alarm column.
            var before = NotificationKinds.Defaults() with { QueueReadyAlarm = true };
            before.Channels.Remove("alarm");
            foreach (var column in before.Channels.Values) column["group.queueReady"] = "Off";
            db.Accounts.Single(a => a.UserId == app.AccountId).NotificationSettings = before;
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();

        var view = await SettingsAsync(app);
        await Assert.That(view["stored"]!.GetValue<bool>()).IsTrue();
        await Assert.That(view["settings"]!["channels"]!["alarm"]!["group.queueReady"]!.GetValue<string>()).IsEqualTo("On");
        await Assert.That(view["settings"]!["channels"]!["alarm"]!["invite"]!.GetValue<string>()).IsEqualTo("Off");
        await Assert.That(view["settings"]!.AsObject().ContainsKey("queueReadyAlarm")).IsFalse();
        await Assert.That(view["settings"]!["notificationAlarmVolume"]!.GetValue<int>()).IsEqualTo(100);

        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("group.queueReady", alice, n => n.Message("Your instance is ready")));
        await app.Jobs.NotificationsAsync();
        var sounded = await live.WaitForAsync<BrowserNotification>();
        await Assert.That((sounded.Chime, sounded.Toast, sounded.Kind, sounded.AlarmSound)).IsEqualTo((true, false, "group.queueReady", ""));

        // Saved again, the row is kept as a row and can be turned off like any other.
        await SaveAsync(app, s => Scope(s, "group.queueReady", "Off", "alarm"));
        await Assert.That((await SettingsAsync(app))["settings"]!["channels"]!["alarm"]!["group.queueReady"]!.GetValue<string>()).IsEqualTo("Off");
        await using (var db = app.CreateDbContext())
            await Assert.That(db.Accounts.Single(a => a.UserId == app.AccountId).NotificationSettings!.QueueReadyAlarm).IsNull();
    }

    [Test]
    public async Task A_browsers_queue_ready_alarm_is_imported_as_the_alarm_row_and_the_alarm_settings_are_checked()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);

        // A browser from before the alarm filter: no alarm column, the switch on.
        var imported = await app.Api.PostAsJsonAsync(Path(app, "/import"), new { noty = new Dictionary<string, string> { ["Online"] = "Friends" }, settings = new { queueReadyAlarm = true, notificationAlarmVolume = 30 } });
        await VrcxScenario.EnsureSuccessAsync(imported, "import");
        var settings = (await SettingsAsync(app))["settings"]!;
        await Assert.That(settings["channels"]!["alarm"]!["group.queueReady"]!.GetValue<string>()).IsEqualTo("On");
        await Assert.That(settings["channels"]!["alarm"]!["Online"]!.GetValue<string>()).IsEqualTo("Off");
        await Assert.That((settings["notificationAlarmVolume"]!.GetValue<int>(), settings["notificationAlarmSound"]!.GetValue<string>())).IsEqualTo((30, ""));

        async Task RefusedAsync(Action<JsonObject> change, string says)
        {
            var body = (await SettingsAsync(app))["settings"]!.AsObject();
            change(body);
            var response = await app.Api.PutAsync(Path(app), JsonContent.Create(body));
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
            await Assert.That((await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString()!).Contains(says);
        }

        await RefusedAsync(s => s["notificationAlarmVolume"] = 101, "notificationAlarmVolume");
        await RefusedAsync(s => s["notificationAlarmSound"] = new string('a', 300), "notificationAlarmSound");
        await RefusedAsync(s => s["channels"]!["alarm"]!["friendRequest"] = "Friends", "not a scope of friendRequest");
        await RefusedAsync(s => s["channels"]!["alarm"]!["Location"] = "On", "not a kind of the alarm channel");
    }

    // A queued instance being ready made no sound for someone away from the PC: the notification
    // stayed off the desktop and was skipped while busy. The alarm picked for it sounds regardless.
    [Test, Regressions.Pr(1955), Regressions.Issue(1954)]
    public async Task Pr_1955_a_queued_instance_being_ready_sounds_the_alarm_while_busy_with_toasts_off()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_n0", "The Lounge");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "group.queueReady", "Off");
            Scope(s, "group.queueReady", "On", "alarm");
            s["desktopToast"] = "Never";
            s["overlayToast"] = "Never";
        });
        await using (var db = app.CreateDbContext())
        {
            db.Users.Single(u => u.Id == app.AccountId).Status = "busy";
            await db.SaveChangesAsync();
        }
        await using var live = await app.ConnectLiveAsync();

        await app.Pipeline.InstanceQueueReadyAsync(Here);
        await app.Jobs.NotificationsAsync();

        var sounded = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "group.queueReady");
        await Assert.That((sounded.Chime, sounded.Toast, sounded.AlarmVolume)).IsEqualTo((true, false, 100u));
    }

    // Users who sort friends into several favorite groups were notified for all of them or none. The
    // groups chosen under Favorite Friends are the ones a "favorites only" notification counts.
    [Test, Regressions.Issue(708), Regressions.Issue(1880)]
    public async Task Issue_1880_favorites_only_notifications_count_only_the_chosen_favorite_groups()
    {
        await using var app = await VrcxScenario.StartAsync();
        var close = app.Vrchat.Friend("usr_close", "Close");
        var other = app.Vrchat.Friend("usr_other", "Other");
        app.Vrchat.Favorite("friend", close.Id, "group_0");
        app.Vrchat.Favorite("friend", other.Id, "group_1");
        await LoginAsync(app);
        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { favoriteFriendGroups = new[] { "friend:group_0" } }), "favorite friend groups");
        await SaveAsync(app, s => Scope(s, "Online", "VIP"));
        await using var pc = await ConnectPcAsync(app);

        await app.Pipeline.FriendOnlineAsync(other, Here);
        await app.Pipeline.FriendOnlineAsync(close, Here);
        await RouteAsync(app, pc);

        var shown = await pc.NextNotificationAsync();
        await Assert.That((shown.Title, shown.Desktop)).IsEqualTo(("Close", true));
        await pc.PingAsync();
        await Assert.That(pc.Received.Count(m => m.Action?.ShowNotification is not null)).IsEqualTo(1);
    }

    // Someone wanted one favorites list announced on the desktop and others in game. A channel can
    // have favorite groups of its own; one without follows the account's, as every channel did.
    [Test, Regressions.Issue(1930)]
    public async Task Issue_1930_a_channel_with_its_own_favorite_groups_does_not_change_the_others()
    {
        await using var app = await VrcxScenario.StartAsync();
        var close = app.Vrchat.Friend("usr_close", "Close");
        var other = app.Vrchat.Friend("usr_other", "Other");
        var local = app.Vrchat.Friend("usr_local", "Local");
        app.Vrchat.Favorite("friend", close.Id, "group_0");
        app.Vrchat.Favorite("friend", other.Id, "group_1");
        await LoginAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsJsonAsync(app.AccountPath("favorites/local"), new { type = "Friend", targetId = local.Id, group = "Work" }), "local favorite");
        await VrcxScenario.EnsureSuccessAsync(
            await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { favoriteFriendGroups = new[] { "friend:group_0" } }), "favorite friend groups");
        await SaveAsync(app, s =>
        {
            Scope(s, "Online", "VIP");
            s["browserToast"] = "Always";
            s["favoriteGroups"] = new JsonObject { ["desktop"] = new JsonArray("friend:group_1", "local:Work"), ["wrist"] = new JsonArray() };
        });
        await using var pc = await ConnectPcAsync(app);

        foreach (var friend in new[] { close, other, local }) await app.Pipeline.FriendOnlineAsync(friend, Here);
        var routed = await RouteAsync(app, pc);

        // The browser follows the account's one group, the desktop its own two, the wrist every group.
        int On(string channel) => routed.Count(r => r.Kind == "Online" && r.Channels.Contains(channel));
        await Assert.That((On("browser"), On("desktop"), On("wrist"))).IsEqualTo((1, 2, 3));
        var toasts = pc.Received.Select(m => m.Action?.ShowNotification).Where(n => n is { Desktop: true }).Select(n => n!.Title).ToArray();
        await Assert.That(toasts).IsEquivalentTo(new[] { "Other", "Local" });

        async Task<string> OwnAsync() => (await SettingsAsync(app))["settings"]!["favoriteGroups"]!.ToJsonString();
        // A local group's new name is followed, and a channel left with no group goes back to the account's.
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(app.AccountPath("favorites/local/groups"), new { type = "Friend", name = "Work", newName = "Office" }), "rename");
        await Assert.That(await OwnAsync()).Contains("local:Office").And.DoesNotContain("local:Work");
        await SaveAsync(app, s => s["favoriteGroups"]!["tts"] = new JsonArray("local:Office"));
        await VrcxScenario.EnsureSuccessAsync(await app.Api.DeleteAsync(app.AccountPath("favorites/local/groups?type=Friend&name=Office")), "delete");
        var left = (await SettingsAsync(app))["settings"]!["favoriteGroups"]!.AsObject();
        await Assert.That(left.Select(g => g.Key)).IsEquivalentTo(new[] { "desktop", "wrist" });
        await Assert.That(left["desktop"]!.ToJsonString()).IsEqualTo("[\"friend:group_1\"]");
    }

    // What had been announced was remembered for as long as the app ran, so memory grew all
    // session. Only the last minute is kept, which is all the duplicate check reads.
    [Test, Regressions.Pr(1594)]
    public async Task Pr_1594_what_was_announced_is_forgotten_after_a_minute()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.Friend("usr_bob", "Bob");
        var carol = app.Vrchat.Friend("usr_carol", "Carol");
        await LoginAsync(app);
        await SaveAsync(app, s => Scope(s, "Online", "Friends"));
        await app.Pipeline.FriendOnlineAsync(alice, Here);
        await app.Pipeline.FriendOnlineAsync(bob, Here);
        await app.Jobs.NotificationsAsync();
        await Assert.That(Remembered(app)).IsEqualTo(2);

        app.Time.Advance(TimeSpan.FromMinutes(2));
        await app.Pipeline.FriendOnlineAsync(carol, Here);
        await app.Jobs.NotificationsAsync();

        await Assert.That(Remembered(app)).IsEqualTo(1);
    }

    // The memory is private and nothing a user sees shows its size, so the test reads it.
    private static int Remembered(VrcxScenario app)
    {
        var router = app.Services.GetRequiredService<NotificationRouter>();
        var states = (System.Collections.IDictionary)typeof(NotificationRouter)
            .GetField("_states", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(router)!;
        var state = states[app.AccountId!]!;
        return ((System.Collections.ICollection)state.GetType().GetField("Played")!.GetValue(state)!).Count;
    }

    [Test, Regressions.Issue(315)]
    public async Task Issue_315_the_agents_microphone_reset_event_names_the_device_in_the_notification()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s => s["browserToast"] = "Always");
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"));
        await app.Jobs.NotificationsAsync();
        await using var live = await app.ConnectLiveAsync();

        const string text = "Audio device changed, mic set to 'Mic (NVIDIA Broadcast)'";
        await pc.SendLogAsync(GameLog.Event(text));
        await app.Jobs.NotificationsAsync();
        var shown = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "Event" && n.Body.Contains(text));
        await Assert.That(shown.Toast).IsTrue();
    }

    // A broken video player spammed VideoError lines and each was read aloud. They are Miscellaneous
    // Events, so turning those off for speech silences them and leaves the toast.
    [Test, Regressions.Issue(1039)]
    public async Task Issue_1039_video_errors_are_not_spoken_once_miscellaneous_events_are_off_for_speech()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            s["browserToast"] = "Always";
            s["notificationTts"] = "Always";
        });
        await using var pc = await ConnectPcAsync(app);
        await pc.SendLogAsync(GameLog.Location(Here, "The Lounge"));
        await app.Jobs.NotificationsAsync();
        await using var live = await app.ConnectLiveAsync();
        await live.SendAsync(new ClientMessage { BrowserDelivery = new BrowserDelivery { AccountId = app.AccountId, Audio = true } });
        await live.PingAsync();

        await pc.SendLogAsync(GameLog.Event("VideoError: first"));
        await app.Jobs.NotificationsAsync();
        var spoken = await live.WaitForAsync<BrowserNotification>(n => n.Body.Contains("VideoError: first"));
        await Assert.That(spoken.Speech).Contains("VideoError: first");

        await SaveAsync(app, s => Scope(s, "Event", "Off", "tts"));
        app.Time.Advance(TimeSpan.FromSeconds(5));
        await pc.SendLogAsync(GameLog.Event("VideoError: second"));
        await app.Jobs.NotificationsAsync();
        var silent = await live.WaitForAsync<BrowserNotification>(n => n.Body.Contains("VideoError: second"));
        await Assert.That((silent.Toast, silent.Speech)).IsEqualTo((true, ""));
    }

    // Users could not say when the VR overlay should notify: never, only in VRChat, only outside it,
    // or always. The overlays follow their own condition.
    [Test, Regressions.Pr(1043), Regressions.Issue(764)]
    [Arguments("Never", true, false)]
    [Arguments("Game Running", true, true)]
    [Arguments("Game Running", false, false)]
    [Arguments("Game Closed", false, true)]
    [Arguments("Game Closed", true, false)]
    [Arguments("Always", false, true)]
    public async Task Pr_1043_the_vr_overlay_notifies_under_the_chosen_condition(string condition, bool gameRunning, bool shown)
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            Scope(s, "Online", "Friends");
            s["overlayToast"] = condition;
        });
        await using var pc = await ConnectPcAsync(app, running: gameRunning);
        await RouteAsync(app, pc);

        await app.Pipeline.FriendOnlineAsync(alice, Here);
        var routed = await RouteAsync(app, pc);

        var channels = routed.SelectMany(r => r.Channels).ToArray();
        await Assert.That(channels.Contains(NotificationChannels.Overlay)).IsEqualTo(shown);
        var message = await pc.NextNotificationAsync();
        await Assert.That((message.SteamvrOverlay, message.Xsoverlay, message.OvrtoolkitHud)).IsEqualTo((shown, shown, shown));
    }

    // Invites and invite requests never showed up on the wrist overlay's feed.
    [Test, Regressions.Issue(1093)]
    public async Task Issue_1093_invites_and_invite_requests_reach_the_wrist_feed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await using var pc = await ConnectPcAsync(app);
        await RouteAsync(app, pc);

        foreach (var type in new[] { "invite", "requestInvite", "inviteResponse", "requestInviteResponse" })
            await app.Pipeline.NotificationAsync(app.Vrchat.Notification(type, alice, n => n.Details(new JsonObject { ["worldId"] = Here, ["worldName"] = "The Lounge" })));
        await RouteAsync(app, pc);

        var rows = pc.Received.Where(m => m.Action?.UpdateWristFeed is not null).Select(m => m.Action.UpdateWristFeed).Last().Rows;
        await Assert.That(rows.Count(r => r.Name == "Alice")).IsEqualTo(4);
        foreach (var said in new[] { "has invited you", "has requested an invite", "has responded to your invite ", "has responded to your invite request" })
            await Assert.That(rows.Any(r => r.Text.Contains(said, StringComparison.Ordinal))).IsTrue().Because(said);
    }

    // The router heard the bus through a browser's lossy buffer (1024 events, the oldest dropped), so a
    // first sync or an import that published more while it was inside one pass lost notifications for
    // good. It has a subscription of its own that drops nothing.
    [Test]
    public async Task A_burst_of_more_events_than_a_browsers_buffer_holds_is_all_routed()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveAsync(app);
        await using var pc = await ConnectPcAsync(app);
        var bus = app.Services.GetRequiredService<VRCX.Common.Services.Live.ILiveEventBus>();
        const int count = 1500;

        for (var i = 0; i < count; i++)
            bus.Publish(VRCX.Common.Services.Live.LiveEvents.Friendship(app.AccountId!, $"usr_burst{i}", $"Burst {i}", isFriend: true, friendNumber: i + 1));
        var routed = await RouteAsync(app, pc);

        await Assert.That(routed.Count(r => r.Kind == "Friend")).IsEqualTo(count);
    }

    // What the router does not read costs it no memory: a burst of events it has no use for is not queued.
    [Test]
    public async Task Events_that_are_none_of_the_routers_business_are_not_queued_for_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        var bus = app.Services.GetRequiredService<VRCX.Common.Services.Live.ILiveEventBus>();
        var router = app.Services.GetRequiredService<NotificationRouter>();

        for (var i = 0; i < 5000; i++) bus.Publish(VRCX.Common.Services.Live.LiveEvents.Content("avatar", $"avtr_{i}", "x"));

        await Assert.That(router.QueuedEvents).IsEqualTo(0);
    }
}
