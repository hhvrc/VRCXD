using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Notifications.Routing;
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

    private static void Scope(JsonObject settings, string kind, string scope, params string[] channels)
    {
        foreach (var channel in channels.Length > 0 ? channels : NotificationChannels.All)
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

    [Test]
    public async Task A_friend_coming_online_is_toasted_on_the_pc_with_no_browser_connected()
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

    [Test]
    public async Task The_wrist_feed_keeps_25_rows_pins_travelling_friends_and_is_drawn_as_the_settings_say()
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
    public async Task Posts_to_a_webhook_are_spaced_and_what_arrives_meanwhile_is_coalesced()
    {
        await using var app = await VrcxScenario.StartAsync();
        await LoginAsync(app);
        await SaveWebhookAsync(app);
        var queue = app.Services.GetRequiredService<NotificationWebhookQueue>();
        queue.Spacing = TimeSpan.FromMilliseconds(600);
        var at = app.Time.GetUtcNow();
        QueuedWebhookNotification One(int i) => new("OnPlayerJoined", $"Guest {i}", "has joined", $"Guest {i} has joined", at);

        queue.Enqueue(app.AccountId!, "Me", [One(0)]);
        var first = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.SingleEvent);
        // Three more while the spacing holds the next post back: they leave together.
        queue.Enqueue(app.AccountId!, "Me", [One(1)]);
        queue.Enqueue(app.AccountId!, "Me", [One(2), One(3)]);
        var second = await app.Webhooks.WaitForEventAsync(NotificationWebhookQueue.CoalescedEvent);

        await Assert.That(second.Json.GetProperty("text").GetString()).IsEqualTo("Guest 1 has joined\nGuest 2 has joined\nGuest 3 has joined");
        // The spacing is between the starts of two posts; the receiver sees each a little after it started.
        await Assert.That(second.ReceivedAt - first.ReceivedAt).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(300));
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(2);
    }

    [Test]
    public async Task An_open_page_is_sent_the_toast_and_the_speech_the_server_decided()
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
    public async Task A_queued_instance_being_ready_chimes_in_the_page_when_the_alarm_is_on()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await LoginAsync(app);
        await SaveAsync(app, s =>
        {
            s["queueReadyAlarm"] = true;
            Scope(s, "group.queueReady", "Off");
        });
        await using var live = await app.ConnectLiveAsync();

        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("group.queueReady", alice, n => n.Message("Your instance is ready")));
        await app.Jobs.NotificationsAsync();

        // Whatever the filters say, as the original's queue ready alarm.
        var chime = await live.WaitForAsync<BrowserNotification>();
        await Assert.That((chime.Chime, chime.Toast, chime.Kind)).IsEqualTo((true, false, "group.queueReady"));
    }
}
