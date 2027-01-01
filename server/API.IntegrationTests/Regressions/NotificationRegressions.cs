using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Regressions;

[Category("Regression")]
public sealed class NotificationRegressions
{
    private static async Task<JsonElement[]> NotificationsAsync(VrcxScenario app, bool includeHidden = false) =>
        (await app.GetJsonAsync(app.AccountPath($"notifications?pageSize=500&includeHidden={(includeHidden ? "true" : "false")}"))).GetProperty("items").EnumerateArray().ToArray();

    // Accepting a friend request that was already answered elsewhere: VRChat says 404, and the
    // original then hid it instead of leaving a request that can never be acted on.
    [Test, Pr(1025), Issue(1024)]
    public async Task Pr_1025_accepting_a_friend_request_vrchat_already_dropped_hides_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.User("usr_bob", "Bob");
        var request = app.Vrchat.Notification("friendRequest", bob);
        await app.LoginAsync();
        await Assert.That((await NotificationsAsync(app)).Select(n => n.GetProperty("id").GetString())).Contains(request.Id);

        app.Vrchat.Fail("PUT", $"auth/user/notifications/{request.Id}/accept", HttpStatusCode.NotFound, "that friend request could not be found");
        var accept = await app.Api.PostAsync(app.AccountPath($"notifications/{request.Id}/accept"), null);

        await Assert.That(accept.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        app.Vrchat.AssertCalled("PUT", $"auth/user/notifications/{request.Id}/accept");
        await Assert.That((await NotificationsAsync(app)).Select(n => n.GetProperty("id").GetString())).DoesNotContain(request.Id);
    }

    // Upstream 8397c5f8: a refresh VRChat rate-limits stops refreshes for two minutes, so
    // retrying does not keep the 429 going.
    [Test]
    public async Task A_rate_limited_notification_refresh_backs_off()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Fail("GET", "auth/user/notifications", HttpStatusCode.TooManyRequests, "slow down");
        app.Vrchat.ClearRequests();

        var first = await app.Api.PostAsync(app.AccountPath("notifications/refresh"), null);
        await Assert.That(first.StatusCode).IsNotEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.RequestsTo("GET", "auth/user/notifications")).IsNotEmpty();

        app.Vrchat.ClearRequests();
        var second = await app.Api.PostAsync(app.AccountPath("notifications/refresh"), null);
        await Assert.That(second.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.RequestsTo("GET", "auth/user/notifications")).IsEmpty();
    }

    // The issue itself: a notification answered on another platform could not be deleted from the
    // log. Taking a row off the page is local and must not depend on VRChat at all.
    [Test, Issue(1024)]
    public async Task Issue_1024_removing_a_notification_from_the_log_never_asks_vrchat()
    {
        await using var app = await VrcxScenario.StartAsync();
        var bob = app.Vrchat.User("usr_bob", "Bob");
        var request = app.Vrchat.Notification("friendRequest", bob);
        await app.LoginAsync();
        app.Vrchat.RemoveNotification(request.Id);
        app.Vrchat.ClearRequests();

        var removed = await app.Api.DeleteAsync(app.AccountPath($"notifications/{request.Id}"));

        await Assert.That(removed.StatusCode).IsEqualTo(HttpStatusCode.NoContent);
        await Assert.That(app.Vrchat.Requests.Where(r => r.Path.Contains(request.Id, StringComparison.Ordinal))).IsEmpty();
        await Assert.That((await NotificationsAsync(app, includeHidden: true)).Select(n => n.GetProperty("id").GetString())).DoesNotContain(request.Id);
    }

    // Invites and invite requests vanished when VRCX restarted: VRChat's own list does not keep
    // them, so a reload that trusts it loses them. The server keeps what the pipeline delivered.
    [Test, Issue(931)]
    public async Task Issue_931_invites_and_invite_requests_survive_a_restart_and_a_refresh()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await app.LoginAsync();
        var invite = app.Vrchat.Notification("invite", alice, n => n.Details(new JsonObject { ["worldId"] = "wrld_x:1", ["worldName"] = "X" }));
        var request = app.Vrchat.Notification("requestInvite", alice);
        await app.Pipeline.NotificationAsync(invite);
        await app.Pipeline.NotificationAsync(request);
        // VRChat no longer lists either of them.
        app.Vrchat.RemoveNotification(invite.Id);
        app.Vrchat.RemoveNotification(request.Id);

        await app.RestartAsync();
        var refresh = await app.Api.PostAsync(app.AccountPath("notifications/refresh"), null);
        await Assert.That(refresh.StatusCode).IsEqualTo(HttpStatusCode.NoContent);

        var ids = (await NotificationsAsync(app)).Select(n => n.GetProperty("id").GetString()).ToList();
        await Assert.That(ids).Contains(invite.Id);
        await Assert.That(ids).Contains(request.Id);
    }

    private static async Task EnableAutoAcceptAsync(VrcxScenario app, string mode)
    {
        var settings = JsonNode.Parse((await app.GetJsonAsync(app.AccountPath("settings"))).GetRawText())!.AsObject();
        settings["autoAcceptInviteRequests"] = mode;
        var put = await app.Api.PutAsJsonAsync(app.AccountPath("settings"), settings);
        await VrcxScenario.EnsureSuccessAsync(put, "PUT settings");
    }

    // "Auto Accept Invite Requests" stopped answering after updates (PR 857 fixed one such break;
    // issue 1578 another); PR 999 also hides the request once answered. Here, end to end: a favorite
    // asks over the pipeline while the game is in a public instance. The Selected Favorites groups of
    // issue 889 are AutomationTests.Issue_889_*.
    [Test, Issue(268), Pr(857), Issue(1578), Pr(999)]
    public async Task Pr_857_an_invite_request_from_a_favorite_is_answered_and_hidden()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice", u => u.Active());
        var carol = app.Vrchat.Friend("usr_carol", "Carol", u => u.Active());
        app.Vrchat.Favorite("friend", alice.Id, "group_0");
        await app.LoginAsync();
        await EnableAutoAcceptAsync(app, "All Favorites");
        await using var pc = await app.ConnectDesktopAsync("pc-auto");
        await pc.SendLogAsync(GameLog.Location("wrld_auto:4242~region(eu)", "Auto World"));

        var fromAlice = app.Vrchat.Notification("requestInvite", alice);
        await app.Pipeline.NotificationAsync(fromAlice);
        var fromCarol = app.Vrchat.Notification("requestInvite", carol);
        await app.Pipeline.NotificationAsync(fromCarol);

        var invite = app.Vrchat.AssertCalled("POST", $"invite/{alice.Id}");
        await Assert.That(invite.Json!["instanceId"]!.GetValue<string>()).IsEqualTo("wrld_auto:4242~region(eu)");
        app.Vrchat.AssertCalled("PUT", $"auth/user/notifications/{fromAlice.Id}/hide");
        // Carol is a friend but not a favorite.
        app.Vrchat.AssertNotCalled("POST", $"invite/{carol.Id}");
        var rows = await NotificationsAsync(app, includeHidden: true);
        await Assert.That(rows.Single(n => n.GetProperty("id").GetString() == fromAlice.Id).GetProperty("hidden").GetBoolean()).IsTrue();
        await Assert.That(rows.Single(n => n.GetProperty("id").GetString() == fromCarol.Id).GetProperty("hidden").GetBoolean()).IsFalse();
    }

    // Auto accept tried to invite to instances the account may not invite to (someone else's
    // invite or friends instance) and failed. As the original's checkCanInvite: no invite is sent.
    [Test, Pr(820)]
    public async Task Pr_820_no_auto_invite_to_an_instance_the_account_cannot_invite_to()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice", u => u.Active());
        app.Vrchat.Favorite("friend", alice.Id, "group_0");
        await app.LoginAsync();
        await EnableAutoAcceptAsync(app, "All Favorites");
        await using var pc = await app.ConnectDesktopAsync("pc-auto-private");
        await pc.SendLogAsync(GameLog.Location("wrld_auto:4242~private(usr_someone)~region(eu)", "Auto World"));

        var request = app.Vrchat.Notification("requestInvite", alice);
        await app.Pipeline.NotificationAsync(request);

        app.Vrchat.AssertNotCalled("POST", $"invite/{alice.Id}");
        app.Vrchat.AssertNotCalled("PUT", $"auth/user/notifications/{request.Id}/hide");
        var rows = await NotificationsAsync(app, includeHidden: true);
        await Assert.That(rows.Single(n => n.GetProperty("id").GetString() == request.Id).GetProperty("hidden").GetBoolean()).IsFalse();
    }

    // The original noted group changes (rename, new owner, own roles, leaving) in the notification
    // log; the port never made them.
    [Test, Issue(762), Issue(919)]
    public async Task Issue_762_a_renamed_or_left_group_logs_a_group_change()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var club = app.Vrchat.Group("grp_club", "Club");
        var guild = app.Vrchat.Group("grp_guild", "Guild");
        app.Vrchat.Member(me.Id, club);
        app.Vrchat.Member(me.Id, guild);
        await app.LoginAsync();
        await Assert.That((await NotificationsAsync(app)).Count(n => n.GetProperty("type").GetString() == "groupChange")).IsEqualTo(0);

        club.Set("name", "Club Renamed");
        app.Vrchat.LeaveGroup(me.Id, guild.Id);
        await app.SyncAsync();

        var messages = (await NotificationsAsync(app)).Where(n => n.GetProperty("type").GetString() == "groupChange").Select(n => n.GetProperty("message").GetString()).ToList();
        await Assert.That(messages).Contains("Name changed from Club to Club Renamed");
        await Assert.That(messages).Contains("Left group");
        await Assert.That(messages.Count).IsEqualTo(2);
    }

    // Changes to the account's own group kept logging "Left group" for a group it never left.
    // VRChat's group list can leave a group out; as the original's onGroupLeft, the group itself
    // is asked first, and a "member" answer keeps it.
    [Test, Issue(1455)]
    public async Task Issue_1455_a_group_missing_from_the_list_that_vrchat_still_calls_joined_is_not_left()
    {
        await using var app = await VrcxScenario.StartAsync();
        var me = app.Vrchat.SetMe();
        var own = app.Vrchat.Group("grp_own", "Own", g => g.Set("ownerId", "usr_me"));
        var guild = app.Vrchat.Group("grp_guild", "Guild");
        app.Vrchat.Member(me.Id, own);
        app.Vrchat.Member(me.Id, guild);
        await app.LoginAsync();

        // Nothing missing from the list: no group is looked up on its own.
        app.Vrchat.ClearRequests();
        await app.SyncAsync();
        await Assert.That(app.Vrchat.Calls.Where(c => c.EndsWith("?includeRoles=false", StringComparison.Ordinal))).IsEmpty();

        // The list leaves the own group out while the group still says member; Guild is really left.
        var stillJoined = (JsonObject)own.Json.DeepClone();
        stillJoined["membershipStatus"] = "member";
        app.Vrchat.LeaveGroup(me.Id, own.Id);
        app.Vrchat.On("GET", $"groups/{own.Id}", _ => VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(stillJoined));
        app.Vrchat.LeaveGroup(me.Id, guild.Id);
        await app.SyncAsync();
        await app.SyncAsync();

        app.Vrchat.AssertCalled("GET", $"groups/{own.Id}");
        var left = (await NotificationsAsync(app)).Where(n => n.GetProperty("type").GetString() == "groupChange").ToList();
        await Assert.That(left.Select(n => n.GetProperty("message").GetString()!)).IsEquivalentTo(["Left group"]);
        await Assert.That(left.Single().GetProperty("link").GetString()).IsEqualTo($"group:{guild.Id}");
        await using var db = app.CreateDbContext();
        var memberships = await db.GroupMembers.Where(m => m.UserId == me.Id).ToListAsync();
        await Assert.That(memberships.Single(m => m.GroupId == own.Id).LeftAt).IsNull();
        await Assert.That(memberships.Single(m => m.GroupId == guild.Id).LeftAt).IsNotNull();
    }

    // Marking many at once: a refusal partway used to leave every row unread here, although VRChat
    // already had the ones before it.
    [Test, Issue(1656)]
    public async Task Issue_1656_mark_all_seen_keeps_the_ones_vrchat_took_before_it_refused_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        foreach (var i in Enumerable.Range(0, 12))
            app.Vrchat.NotificationV2("group.announcement", new JsonObject { ["title"] = "News", ["message"] = "hello" }, $"not_all{i:00}");
        await app.LoginAsync();
        var asked = 0;
        foreach (var i in Enumerable.Range(0, 12))
            app.Vrchat.On("POST", $"notifications/not_all{i:00}/see", _ => Interlocked.Increment(ref asked) == 12
                ? VRCX.Testing.FakeVrchat.FakeVrchatApi.Error(HttpStatusCode.InternalServerError, "broken")
                : VRCX.Testing.FakeVrchat.FakeVrchatApi.Ok(new JsonObject()));

        var response = await app.Api.PostAsync(app.AccountPath("notifications/see-all"), null);

        await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.BadGateway);
        var seen = (await NotificationsAsync(app)).Count(n => n.GetProperty("seen").GetBoolean());
        await Assert.That(seen).IsEqualTo(11);
    }

    // Another program could add an entry to the game log but not without a notification popping up
    // for it, even when it had told the user itself. An entry sent with notify false is only logged.
    [Test, Pr(1337), Issue(1335)]
    public async Task Pr_1337_an_external_event_that_asks_for_no_notification_is_only_logged()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await QuietPcAsync(app);
        await using var live = await app.ConnectLiveAsync();

        await pc.SendIpcAsync(Ipc.External("sleep mode enabled", notify: false));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external_quiet"));
        await app.Jobs.NotificationsAsync();
        await live.AssertNoneAsync<BrowserNotification>();

        await pc.SendIpcAsync(Ipc.External("headset battery low"));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external"));
        await app.Jobs.NotificationsAsync();
        var shown = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "External");
        await Assert.That(shown.Body).Contains("headset battery low");
        var rows = (await app.GetJsonAsync(app.AccountPath("game-log?types=External&limit=10"))).EnumerateArray()
            .Select(r => r.GetProperty("message").GetString()!).ToList();
        await Assert.That(rows).IsEquivalentTo(["sleep mode enabled", "headset battery low"]);
    }

    // The same, with the quiet entry arriving before the router has handled a notifying one: the
    // notifying one is the one to show.
    [Test, Pr(1337)]
    public async Task Pr_1337_a_quiet_external_event_does_not_take_a_notifying_ones_place()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await QuietPcAsync(app);
        await using var live = await app.ConnectLiveAsync();

        await pc.SendIpcAsync(Ipc.External("headset battery low"));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external"));
        await pc.SendIpcAsync(Ipc.External("sleep mode enabled", notify: false));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external_quiet"));
        await app.Jobs.NotificationsAsync();

        var shown = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "External");
        await Assert.That(shown.Body).Contains("headset battery low");
    }

    // Each one that asks to be notified is, however many arrive between two passes of the router, and
    // none of the quiet ones between them.
    [Test, Pr(1337)]
    public async Task Pr_1337_every_notifying_external_event_of_a_pass_is_shown_in_order()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await QuietPcAsync(app);
        await using var live = await app.ConnectLiveAsync();

        await pc.SendIpcAsync(Ipc.External("headset battery low"));
        await pc.SendIpcAsync(Ipc.External("sleep mode enabled", notify: false));
        await pc.SendIpcAsync(Ipc.External("controller battery low"));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external"));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external_quiet"));
        await live.WaitForAsync<GameLogStored>(g => g.Kinds.Contains("external"));
        await app.Jobs.NotificationsAsync();

        var first = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "External");
        var second = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "External");
        await Assert.That(first.Body).Contains("headset battery low");
        await Assert.That(second.Body).Contains("controller battery low");
        await live.PingAsync();
        await Assert.That(live.All<BrowserNotification>().Count).IsEqualTo(2);
    }

    // The original queues the game log's notification as each entry is stored, so two events,
    // videos or portals that arrive between two passes of the router are each shown, oldest first.
    [Test]
    public async Task Every_event_video_and_portal_row_of_a_pass_is_shown_in_order()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await QuietPcAsync(app);
        await using var live = await app.ConnectLiveAsync();
        var path = app.AccountPath("notification-settings");
        var settings = JsonNode.Parse((await app.GetJsonAsync(path)).GetProperty("settings").GetRawText())!.AsObject();
        foreach (var channel in settings["channels"]!.AsObject())
        {
            var kinds = channel.Value!.AsObject();
            if (kinds.ContainsKey("Event")) kinds["Event"] = "On";
            if (kinds.ContainsKey("VideoPlay")) kinds["VideoPlay"] = "On";
            if (kinds.ContainsKey("PortalSpawn")) kinds["PortalSpawn"] = "Everyone";
        }
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(path, settings), "save notification settings");

        await pc.SendLogAsync(
            GameLog.Event("first event"), GameLog.Event("second event"),
            GameLog.VideoPlay("https://videos.test/one.mp4"), GameLog.VideoPlay("https://videos.test/two.mp4"),
            GameLog.PortalSpawn(), GameLog.PortalSpawn());
        var routed = await app.Jobs.NotificationsAsync();

        await Assert.That(routed.Count(r => r.Kind == "Event")).IsEqualTo(2);
        await Assert.That(routed.Count(r => r.Kind == "VideoPlay")).IsEqualTo(2);
        await Assert.That(routed.Count(r => r.Kind == "PortalSpawn")).IsEqualTo(2);
        var first = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "Event");
        var second = await live.WaitForAsync<BrowserNotification>(n => n.Kind == "Event");
        await Assert.That(first.Body).Contains("first event");
        await Assert.That(second.Body).Contains("second event");
    }

    private const string Lounge = "wrld_lounge:100~region(eu)";

    /// <summary>Saves the account's notification settings after <paramref name="change"/>.</summary>
    private static async Task SaveNotificationSettingsAsync(VrcxScenario app, Action<JsonObject> change)
    {
        var path = app.AccountPath("notification-settings");
        var settings = JsonNode.Parse((await app.GetJsonAsync(path)).GetProperty("settings").GetRawText())!.AsObject();
        change(settings);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(path, settings), "save notification settings");
    }

    /// <summary>One pass of the router, and the PC has read everything the pass sent it.</summary>
    private static async Task RouteAsync(VrcxScenario app, FakeDesktop pc)
    {
        await app.Jobs.NotificationsAsync();
        await pc.PingAsync();
    }

    /// <summary>Logged in, the PC connected with the game running, and the login's sync routed.</summary>
    private static async Task<FakeDesktop> PlayingPcAsync(VrcxScenario app)
    {
        await app.LoginAsync();
        await app.Jobs.NotificationsAsync();
        var pc = await app.ConnectDesktopAsync("pc-overlay");
        await pc.GameRunningAsync(true);
        await RouteAsync(app, pc);
        return pc;
    }

    private static List<ShowNotification> Shown(FakeDesktop pc) =>
        pc.Received.Where(m => m.Action?.ShowNotification is not null).Select(m => m.Action.ShowNotification).ToList();

    private static WristFeed LastWristFeed(FakeDesktop pc) =>
        pc.Received.Where(m => m.Action?.UpdateWristFeed is not null).Select(m => m.Action.UpdateWristFeed).Last();

    // Invites, invite requests and friend requests showed neither on the wrist feed nor as a VR
    // overlay notification.
    [Test, Pr(103), Issue(757)]
    public async Task Pr_103_invites_invite_requests_and_friend_requests_reach_the_wrist_and_the_overlay()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        var bob = app.Vrchat.User("usr_bob", "Bob");
        await using var pc = await PlayingPcAsync(app);

        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("invite", alice, n => n.Details(new JsonObject { ["worldId"] = Lounge, ["worldName"] = "The Lounge" })));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", alice));
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("friendRequest", bob));
        await RouteAsync(app, pc);

        var rows = LastWristFeed(pc).Rows.Select(r => (r.Name, Text: r.Text.TrimEnd())).ToList();
        var overlay = Shown(pc).Where(n => n.SteamvrOverlay).Select(n => (n.Title, Body: n.Body.TrimEnd())).ToList();
        foreach (var expected in new[] { ("Alice", "has invited you to The Lounge public"), ("Alice", "has requested an invite"), ("Bob", "has sent you a friend request") })
        {
            await Assert.That(rows).Contains(expected);
            await Assert.That(overlay).Contains(expected);
        }
    }

    // Join and leave rows drowned the wrist feed although the overlay had already announced them:
    // each place has its own filter.
    [Test, Issue(7), Issue(130), Issue(131)]
    public async Task Issue_130_joins_and_leaves_can_be_left_off_the_wrist_and_still_notify_the_overlay()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await PlayingPcAsync(app);
        await SaveNotificationSettingsAsync(app, s =>
        {
            foreach (var kind in new[] { "OnPlayerJoined", "OnPlayerLeft" })
            {
                s["channels"]!["wrist"]![kind] = "Off";
                s["channels"]!["overlay"]![kind] = "Everyone";
            }
        });
        await pc.SendLogAsync(GameLog.Location(Lounge, "The Lounge"));
        app.Time.Advance(TimeSpan.FromSeconds(31));

        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_guest"));
        await RouteAsync(app, pc);
        await pc.SendLogAsync(GameLog.PlayerLeft("Guest", "usr_guest"));
        await RouteAsync(app, pc);

        var overlay = Shown(pc).Where(n => n.SteamvrOverlay).Select(n => (n.Title, n.Body)).ToList();
        await Assert.That(overlay).Contains(("Guest", "has joined"));
        await Assert.That(overlay).Contains(("Guest", "has left"));
        var rows = LastWristFeed(pc).Rows;
        await Assert.That(rows.Count(r => r.Name == "Guest")).IsEqualTo(0);
        // The feed itself is still drawn.
        await Assert.That(rows.Any(r => r.Text.Contains("The Lounge", StringComparison.Ordinal))).IsTrue();
    }

    // Desktop notifications could not be had without also running the VR overlay.
    [Test, Issue(139), Issue(14)]
    public async Task Issue_139_desktop_notifications_arrive_with_every_vr_overlay_off()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await app.LoginAsync();
        await app.Jobs.NotificationsAsync();
        await SaveNotificationSettingsAsync(app, s =>
        {
            s["channels"]!["desktop"]!["Online"] = "Friends";
            s["desktopToast"] = "Always";
            s["overlayToast"] = "Never";
            s["overlayNotifications"] = false;
            s["xsNotifications"] = false;
            s["ovrtHudNotifications"] = false;
            s["ovrtWristNotifications"] = false;
        });
        // A PC with no SteamVR at all: its agent cannot draw an overlay.
        await using var pc = await app.ConnectDesktopAsync("pc-flat", capabilities: [Capability.Notifications]);

        await app.Pipeline.FriendOnlineAsync(alice, Lounge);
        await RouteAsync(app, pc);

        var shown = Shown(pc).Single();
        await Assert.That((shown.Title, shown.Desktop)).IsEqualTo(("Alice", true));
        await Assert.That((shown.SteamvrOverlay, shown.Xsoverlay, shown.OvrtoolkitHud, shown.OvrtoolkitWrist)).IsEqualTo((false, false, false, false));
        await Assert.That(pc.Received.Any(m => m.Action?.UpdateWristFeed is not null)).IsFalse();
    }

    [Test, Issue(926)]
    public async Task Issue_926_steamvr_overlay_works_with_xsoverlay_disabled()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await using var pc = await PlayingPcAsync(app);
        await SaveNotificationSettingsAsync(app, s =>
        {
            s["channels"]!["overlay"]!["Online"] = "Friends";
            s["channels"]!["xsOverlay"]!["Online"] = "Friends";
            s["overlayToast"] = "Always";
            s["overlayNotifications"] = true;
            s["xsNotifications"] = false;
        });

        await app.Pipeline.FriendOnlineAsync(alice, Lounge);
        await RouteAsync(app, pc);

        var shown = Shown(pc).Single(n => n.SteamvrOverlay);
        await Assert.That(shown.Xsoverlay).IsFalse();
        await Assert.That(shown.Title).Contains("Alice");
    }

    // The original's Linux build labels the XSOverlay switch "WayVR Notifications" and sends the
    // same message to the same port; OVR Toolkit has no Linux build.
    [Test, Pr(1635)]
    public async Task Pr_1635_a_linux_pc_gets_the_xsoverlay_message_and_no_ovr_toolkit()
    {
        await using var app = await VrcxScenario.StartAsync();
        var alice = app.Vrchat.Friend("usr_alice", "Alice");
        await app.LoginAsync();
        await app.Jobs.NotificationsAsync();
        await SaveNotificationSettingsAsync(app, s =>
        {
            foreach (var channel in new[] { "desktop", "xsOverlay", "ovrToolkit" }) s["channels"]![channel]!["Online"] = "Friends";
            s["desktopToast"] = "Always";
            s["overlayToast"] = "Always";
            s["xsNotifications"] = true;
            s["ovrtHudNotifications"] = true;
            s["ovrtWristNotifications"] = true;
        });
        await using var pc = await app.ConnectDesktopAsync("pc-linux", os: "linux");
        await pc.GameRunningAsync(true);

        await app.Pipeline.FriendOnlineAsync(alice, Lounge);
        await RouteAsync(app, pc);

        var shown = Shown(pc).Single();
        await Assert.That((shown.Xsoverlay, shown.OvrtoolkitHud, shown.OvrtoolkitWrist)).IsEqualTo((true, false, false));
    }

    // A blocked player joining was on the wrist feed but raised no overlay notification, so the
    // user did not notice them in time.
    [Test, Issue(198), Issue(316)]
    public async Task Issue_316_a_blocked_player_joining_notifies_the_overlay_when_enabled()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.User("usr_troll", "Troll");
        await using var pc = await PlayingPcAsync(app);
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PostAsync(app.AccountPath("moderations/usr_troll/block"), null), "block");
        // Nothing but the blocked player filter lets this join through to the overlay.
        await SaveNotificationSettingsAsync(app, s =>
        {
            s["channels"]!["overlay"]!["OnPlayerJoined"] = "Off";
            s["channels"]!["overlay"]!["BlockedOnPlayerJoined"] = "Everyone";
        });
        await pc.SendLogAsync(GameLog.Location(Lounge, "The Lounge"));
        app.Time.Advance(TimeSpan.FromSeconds(31));

        await pc.SendLogAsync(GameLog.PlayerJoined("Troll", "usr_troll"));
        await RouteAsync(app, pc);

        var shown = Shown(pc).Single(n => n.SteamvrOverlay);
        await Assert.That((shown.Title, shown.Body)).IsEqualTo(("Troll", "Blocked user has joined"));
    }

    // The wrist's "game up for" timer could not be hidden and ran into the other text.
    [Test, Issue(323)]
    public async Task Issue_323_hiding_the_uptime_takes_the_games_uptime_off_the_wrist_feed()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await PlayingPcAsync(app);
        await pc.SendLogAsync(GameLog.Location(Lounge, "The Lounge"));
        await RouteAsync(app, pc);
        await Assert.That(LastWristFeed(pc).OnlineSinceMs).IsGreaterThan(0UL);

        await SaveNotificationSettingsAsync(app, s => s["wrist"]!["hideUptime"] = true);
        await pc.SendLogAsync(GameLog.PlayerJoined("Guest", "usr_guest"));
        await RouteAsync(app, pc);

        var feed = LastWristFeed(pc);
        await Assert.That(feed.Rows.Any(r => r.Name == "Guest")).IsTrue();
        await Assert.That(feed.OnlineSinceMs).IsEqualTo(0UL);
        // The instance timer beside it stays.
        await Assert.That(feed.LocationSinceMs).IsGreaterThan(0UL);
    }

    // Someone in the instance changing avatar was on neither the wrist feed nor any notification.
    [Test, Issue(368), Issue(372)]
    public async Task Issue_372_an_avatar_change_reaches_the_wrist_feed_and_notifications()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var pc = await PlayingPcAsync(app);
        await SaveNotificationSettingsAsync(app, s =>
        {
            s["channels"]!["wrist"]!["AvatarChange"] = "Everyone";
            s["channels"]!["overlay"]!["AvatarChange"] = "Everyone";
        });
        await pc.SendLogAsync(GameLog.Location(Lounge, "The Lounge"), GameLog.PlayerJoined("Guest", "usr_guest"),
            GameLog.AvatarChange("Guest", "Robot"));
        await RouteAsync(app, pc);
        app.Time.Advance(TimeSpan.FromSeconds(31));

        await pc.SendLogAsync(GameLog.AvatarChange("Guest", "Fox"));
        await RouteAsync(app, pc);

        const string said = "changed into avatar Fox";
        await Assert.That(LastWristFeed(pc).Rows.Select(r => (r.Name, r.Text))).Contains(("Guest", said));
        await Assert.That(Shown(pc).Where(n => n.SteamvrOverlay).Select(n => (n.Title, n.Body))).Contains(("Guest", said));
    }

    // A place in a group instance's queue coming up was nowhere to be seen in VR.
    [Test, Issue(581)]
    public async Task Issue_581_a_group_instance_queue_being_ready_reaches_the_wrist_feed()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.World("wrld_queue", "Busy Club");
        await using var pc = await PlayingPcAsync(app);

        await app.Pipeline.InstanceQueueReadyAsync("wrld_queue:5~group(grp_club)~groupAccessType(public)~region(eu)");
        await RouteAsync(app, pc);

        var row = LastWristFeed(pc).Rows.Single();
        await Assert.That(row.Text).StartsWith("Instance ready to join");
    }

    /// <summary>Logged in, pages shown every toast, the PC in an instance and the router caught up.</summary>
    private static async Task<FakeDesktop> QuietPcAsync(VrcxScenario app)
    {
        await app.LoginAsync();
        var path = app.AccountPath("notification-settings");
        var settings = JsonNode.Parse((await app.GetJsonAsync(path)).GetProperty("settings").GetRawText())!.AsObject();
        settings["browserToast"] = "Always";
        await VrcxScenario.EnsureSuccessAsync(await app.Api.PutAsJsonAsync(path, settings), "save notification settings");
        var pc = await app.ConnectDesktopAsync("pc-quiet");
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me"));
        await pc.SendLogAsync(GameLog.Location("wrld_quiet:1~region(eu)", "Quiet"));
        await app.Jobs.NotificationsAsync();
        return pc;
    }
}
