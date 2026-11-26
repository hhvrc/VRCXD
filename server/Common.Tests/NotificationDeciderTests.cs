using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Tests;

// The notification decision against the original's rules: its filter table
// (legacy/src/shared/constants/feedFilters.js), its four queues and playNoty
// (legacy/src/stores/notification/index.js) and the wrist feed's addEntry
// (legacy/src/stores/sharedFeed.js). Nothing here touches a database.
public class NotificationDeciderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);
    private const string Me = "usr_me";

    /// <summary>Settings with every toast channel always on, so only the scope under test decides.</summary>
    private static NotificationSettings Open(Action<Dictionary<string, Dictionary<string, string>>>? scopes = null, Func<NotificationSettings, NotificationSettings>? change = null)
    {
        var settings = NotificationKinds.Defaults() with
        {
            DesktopToast = "Always", BrowserToast = "Always", NotificationTts = "Always", OverlayToast = "Always", OvrtWristNotifications = true,
        };
        scopes?.Invoke(settings.Channels);
        return change?.Invoke(settings) ?? settings;
    }

    private static NotificationSettings With(string kind, string scope) => Open(channels =>
    {
        foreach (var (channel, column) in channels)
            if (column.ContainsKey(kind)) column[kind] = scope;
    });

    private static NotificationContext Context(bool friend = false, bool favorite = false, string status = "active", Func<NotificationContext, NotificationContext>? change = null)
    {
        var context = new NotificationContext { Now = Now, AccountId = Me, AccountDisplayName = "Me", AccountStatus = status, IsFriend = friend, IsFavorite = favorite, GameRunning = true };
        return change?.Invoke(context) ?? context;
    }

    private static NotificationEvent Event(string kind, string? name = "Alice", string? userId = "usr_alice", DateTimeOffset? at = null) => new()
    {
        Kind = kind, CreatedAt = at ?? Now, UserId = userId, DisplayName = name, SenderUsername = name, VideoName = "A song", Message = "hello",
    };

    /// <summary>The scope rule of each of the original's queues, written out as the original has it.</summary>
    private static bool QueueLets(NotificationSource source, string scope, bool friend, bool favorite) => source switch
    {
        // queueFeedNoty: Everyone, Friends && isFriend, VIP && isFavorite.
        NotificationSource.Feed => scope == "Everyone" || (scope == "Friends" && friend) || (scope == "VIP" && favorite),
        // queueGameLogNoty: On, Everyone, Friends && isFriend, VIP && isFavorite.
        NotificationSource.GameLog => scope is "On" or "Everyone" || (scope == "Friends" && friend) || (scope == "VIP" && favorite),
        // queueNotificationNoty and queueFriendLogNoty: On, Friends (anyone), VIP && isFavorite.
        _ => scope is "On" or "Friends" || (scope == "VIP" && favorite),
    };

    public static IEnumerable<(string Kind, string Scope, bool Friend, bool Favorite)> EveryCombination()
    {
        foreach (var kind in NotificationKinds.All)
            foreach (var scope in kind.Scopes)
                foreach (var (friend, favorite) in new[] { (false, false), (true, false), (true, true) })
                    yield return (kind.Key, scope, friend, favorite);
    }

    [Test]
    [MethodDataSource(nameof(EveryCombination))]
    public async Task Every_kind_and_scope_of_the_table_decides_as_the_originals_queue_does(string kindKey, string scope, bool friend, bool favorite)
    {
        var kind = NotificationKinds.ByKey[kindKey];
        var decision = NotificationDecider.Decide(Event(kindKey), With(kindKey, scope), Context(friend, favorite));

        // The wrist's addEntry: On, Everyone, Friends && isFriend, VIP && isFavorite; a travelling
        // friend is pinned unless Off, or VIP for someone who is not a favorite.
        var wrist = kindKey == "OnPlayerJoining"
            ? scope != "Off" && !(scope == "VIP" && !favorite)
            : scope is "On" or "Everyone" || (scope == "Friends" && friend) || (scope == "VIP" && favorite);
        await Assert.That(decision.Goes(NotificationChannels.Wrist)).IsEqualTo(wrist);

        var toast = !kind.WristOnly && QueueLets(kind.Source, scope, friend, favorite);
        foreach (var channel in NotificationChannels.Silenced)
            await Assert.That(decision.Goes(channel)).IsEqualTo(toast).Because($"{channel} for {kindKey}={scope}, friend {friend}, favorite {favorite}");
        if (toast || wrist) await Assert.That(decision.Message).IsNotNull();
    }

    [Test]
    public async Task The_table_is_the_originals_kinds_scopes_and_defaults()
    {
        await Assert.That(NotificationKinds.All.Length).IsEqualTo(42);
        var defaults = NotificationKinds.Defaults();
        await Assert.That(defaults.Channels.Keys.Order().ToArray()).IsEquivalentTo(NotificationChannels.All.Order().ToArray());
        // sharedFeedFiltersDefaults: a sample of each column, and every default is one of its kind's options.
        await Assert.That(defaults.Channels["desktop"]["OnPlayerJoined"]).IsEqualTo("VIP");
        await Assert.That(defaults.Channels["desktop"]["GPS"]).IsEqualTo("Off");
        await Assert.That(defaults.Channels["webhook"]["invite"]).IsEqualTo("Friends");
        await Assert.That(defaults.Channels["wrist"]["OnPlayerJoined"]).IsEqualTo("Everyone");
        await Assert.That(defaults.Channels["wrist"]["Location"]).IsEqualTo("On");
        await Assert.That(defaults.Channels["wrist"]["group.joinRequest"]).IsEqualTo("On");
        await Assert.That(defaults.Channels["desktop"]["group.joinRequest"]).IsEqualTo("Off");
        await Assert.That(defaults.Channels["desktop"].ContainsKey("Location")).IsFalse();
        foreach (var kind in NotificationKinds.All)
        {
            await Assert.That(kind.Scopes).Contains(kind.Toast);
            await Assert.That(kind.Scopes).Contains(kind.WristDefault);
        }
        // The original's defaults show nothing on the desktop until a When-to-show is picked.
        await Assert.That(defaults.DesktopToast).IsEqualTo("Never");
        await Assert.That(defaults.OverlayToast).IsEqualTo("Game Running");
        await Assert.That(defaults.Dnd.FollowStatus).IsTrue();
    }

    [Test]
    public async Task Each_channel_has_its_own_scope()
    {
        var settings = Open(channels =>
        {
            foreach (var column in channels.Values) column["Online"] = "Off";
            channels["webhook"]["Online"] = "Friends";
            channels["wrist"]["Online"] = "VIP";
        });
        var decision = NotificationDecider.Decide(Event("Online"), settings, Context(friend: true));
        await Assert.That(decision.Channels.ToArray()).IsEquivalentTo(new[] { "webhook" });
    }

    [Test]
    public async Task Do_not_disturb_for_a_time_silences_everything_but_the_wrist_until_it_ends()
    {
        var settings = With("OnPlayerJoined", "Everyone") with { Dnd = new DoNotDisturbSettings { Until = Now.AddHours(1) } };
        var during = NotificationDecider.Decide(Event("OnPlayerJoined"), settings, Context());
        await Assert.That(during.Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });

        var after = NotificationDecider.Decide(Event("OnPlayerJoined", at: Now.AddHours(1)), settings, Context(change: c => c with { Now = Now.AddHours(1) }));
        await Assert.That(after.Channels.Count).IsEqualTo(NotificationChannels.All.Length);
    }

    [Test]
    public async Task Do_not_disturb_until_turned_off_silences_everything_but_the_wrist()
    {
        var settings = With("invite", "Friends") with { Dnd = new DoNotDisturbSettings { Indefinite = true } };
        var decision = NotificationDecider.Decide(Event("invite"), settings, Context(friend: true, change: c => c with { Now = Now.AddYears(1) }) with { });
        await Assert.That(NotificationChannels.Silenced.Any(decision.Goes)).IsFalse();
        await Assert.That(NotificationDecider.Explicit(settings.Dnd, Now.AddYears(1))).IsTrue();
    }

    [Test]
    public async Task A_busy_status_is_do_not_disturb_unless_the_setting_says_otherwise()
    {
        // The original's playNoty: nothing plays while the status is busy.
        var settings = With("Online", "Friends");
        var busy = NotificationDecider.Decide(Event("Online"), settings, Context(friend: true, status: "busy"));
        await Assert.That(busy.Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });

        var ignoring = settings with { Dnd = new DoNotDisturbSettings { FollowStatus = false } };
        var played = NotificationDecider.Decide(Event("Online"), ignoring, Context(friend: true, status: "busy"));
        await Assert.That(played.Goes("desktop")).IsTrue();
        await Assert.That(played.Goes("webhook")).IsTrue();
    }

    [Test]
    public async Task A_test_notification_plays_through_do_not_disturb()
    {
        var settings = Open() with { Dnd = new DoNotDisturbSettings { Indefinite = true } };
        var decision = NotificationDecider.Decide(new NotificationEvent { Kind = "Event", CreatedAt = Now.AddHours(-1), Data = "Test notification.", Forced = true }, settings, Context(status: "busy"));
        await Assert.That(decision.Goes("desktop")).IsTrue();
        await Assert.That(decision.Message!.Body).IsEqualTo("Test notification.");
    }

    [Test]
    public async Task Nothing_plays_before_the_friends_are_known()
    {
        var decision = NotificationDecider.Decide(Event("Online"), With("Online", "Friends"), Context(friend: true, change: c => c with { FriendsLoaded = false }));
        await Assert.That(decision.Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });
    }

    [Test]
    public async Task Joins_within_thirty_seconds_of_entering_an_instance_are_not_announced()
    {
        // queueGameLogNoty: lastLocation.date + 30 seconds.
        var settings = With("OnPlayerJoined", "Everyone");
        var entered = Now.AddSeconds(-30);
        var arriving = NotificationDecider.Decide(Event("OnPlayerJoined"), settings, Context(change: c => c with { EnteredAt = entered }));
        await Assert.That(arriving.Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });

        var later = NotificationDecider.Decide(Event("OnPlayerJoined", at: Now.AddSeconds(1)), settings, Context(change: c => c with { EnteredAt = entered, Now = Now.AddSeconds(1) }));
        await Assert.That(later.Goes("desktop")).IsTrue();

        // Only the plain join: the blocked and muted joins are commented out of that rule.
        var blocked = NotificationDecider.Decide(Event("BlockedOnPlayerJoined"), With("BlockedOnPlayerJoined", "Everyone"), Context(change: c => c with { EnteredAt = entered }));
        await Assert.That(blocked.Goes("desktop")).IsTrue();
    }

    [Test]
    [Arguments("OnPlayerLeft")]
    [Arguments("BlockedOnPlayerLeft")]
    [Arguments("MutedOnPlayerLeft")]
    public async Task Leaves_within_five_seconds_of_the_account_leaving_are_not_announced(string kind)
    {
        // queueGameLogNoty: lastLocationDestinationTime + 5 seconds.
        var settings = With(kind, "Everyone");
        var leaving = Now.AddSeconds(-5);
        var own = NotificationDecider.Decide(Event(kind), settings, Context(change: c => c with { LeavingAt = leaving }));
        await Assert.That(own.Goes("desktop")).IsFalse();

        var later = NotificationDecider.Decide(Event(kind, at: Now.AddSeconds(1)), settings, Context(change: c => c with { LeavingAt = leaving, Now = Now.AddSeconds(1) }));
        await Assert.That(later.Goes("desktop")).IsTrue();
    }

    [Test]
    public async Task The_accounts_own_joins_are_not_announced_and_not_on_its_wrist()
    {
        var settings = With("OnPlayerJoined", "Everyone");
        // By name, as queueGameLogNoty: the log may not carry the id.
        var byName = NotificationDecider.Decide(Event("OnPlayerJoined", name: "Me", userId: null), settings, Context());
        await Assert.That(NotificationChannels.Silenced.Any(byName.Goes)).IsFalse();
        // By id, as addEntry.
        var byId = NotificationDecider.Decide(Event("OnPlayerJoined", name: "Me", userId: Me), settings, Context());
        await Assert.That(byId.Channels).IsEmpty();
    }

    [Test]
    public async Task A_video_plays_only_with_a_name_and_also_when_the_account_asked_for_it()
    {
        var settings = With("VideoPlay", "On");
        var unnamed = NotificationDecider.Decide(Event("VideoPlay") with { VideoName = null }, settings, Context());
        await Assert.That(unnamed.Goes("desktop")).IsFalse();

        var own = NotificationDecider.Decide(Event("VideoPlay", name: "Me", userId: null), settings, Context());
        await Assert.That(own.Goes("desktop")).IsTrue();
        await Assert.That(own.Message!.Title).IsEqualTo("Now playing");
        await Assert.That(own.Message.Body).IsEqualTo("A song (Me)");
        await Assert.That(own.Message.Text).IsEqualTo("Now playing: A song (Me)");
    }

    [Test]
    public async Task The_same_kind_and_name_plays_once_per_created_at()
    {
        // playNoty's notyMap.
        var settings = With("Online", "Friends");
        var first = NotificationDecider.Decide(Event("Online"), settings, Context(friend: true));
        await Assert.That(first.Played).IsEqualTo("Online,Alice");
        await Assert.That(first.Goes("desktop")).IsTrue();

        var again = NotificationDecider.Decide(Event("Online"), settings, Context(friend: true, change: c => c with { LastPlayedAt = Now }));
        await Assert.That(again.Goes("desktop")).IsFalse();
        await Assert.That(again.Played).IsNull();
        // The wrist is a list: it has no once-only rule.
        await Assert.That(again.Goes("wrist")).IsTrue();

        var newer = NotificationDecider.Decide(Event("Online", at: Now.AddSeconds(2)), settings, Context(friend: true, change: c => c with { LastPlayedAt = Now, Now = Now.AddSeconds(2) }));
        await Assert.That(newer.Goes("desktop")).IsTrue();

        // A name change is remembered under the old name.
        var renamed = Event("DisplayName", name: "Alicia") with { PreviousDisplayName = "Alice" };
        await Assert.That(NotificationDecider.DedupeKey(renamed)).IsEqualTo("DisplayName,Alice");
        // No name, no key: such an event is never held back.
        await Assert.That(NotificationDecider.DedupeKey(new NotificationEvent { Kind = "Event", CreatedAt = Now, Data = "x" })).IsNull();
    }

    [Test]
    public async Task Nothing_older_than_a_minute_plays_but_it_is_remembered()
    {
        var settings = With("Online", "Friends");
        var stale = NotificationDecider.Decide(Event("Online", at: Now.AddSeconds(-61)), settings, Context(friend: true));
        await Assert.That(NotificationChannels.Silenced.Any(stale.Goes)).IsFalse();
        await Assert.That(stale.Played).IsEqualTo("Online,Alice");

        var fresh = NotificationDecider.Decide(Event("Online", at: Now.AddSeconds(-60)), settings, Context(friend: true));
        await Assert.That(fresh.Goes("desktop")).IsTrue();
    }

    [Test]
    public async Task A_move_to_a_private_instance_is_dropped_everywhere_when_private_is_hidden()
    {
        var settings = With("GPS", "Friends") with { HidePrivateFromFeed = true };
        var hidden = NotificationDecider.Decide(Event("GPS") with { Location = "private" }, settings, Context(friend: true));
        await Assert.That(hidden.Channels).IsEmpty();
        var shown = NotificationDecider.Decide(Event("GPS") with { Location = "wrld_1:1", WorldName = "Home" }, settings, Context(friend: true));
        await Assert.That(shown.Goes("wrist")).IsTrue();
        await Assert.That(shown.Message!.Body).IsEqualTo("is in Home public");
    }

    [Test]
    [Arguments("Always", false, false, false, true)]
    [Arguments("Never", true, true, false, false)]
    [Arguments("Game Running", true, false, false, true)]
    [Arguments("Game Running", false, false, false, false)]
    [Arguments("Game Closed", false, false, false, true)]
    [Arguments("Game Closed", true, false, false, false)]
    [Arguments("Inside VR", false, true, false, true)]
    [Arguments("Inside VR", true, false, false, false)]
    [Arguments("Outside VR", true, false, false, true)]
    [Arguments("Outside VR", true, true, false, false)]
    [Arguments("Desktop Mode", true, false, true, true)]
    [Arguments("Desktop Mode", true, false, false, false)]
    [Arguments("Desktop Mode", false, false, true, false)]
    public async Task The_when_to_show_conditions_are_the_originals(string condition, bool game, bool steamVr, bool noVr, bool expected)
    {
        var context = Context(change: c => c with { GameRunning = game, SteamVrRunning = steamVr, GameNoVr = noVr });
        await Assert.That(NotificationDecider.Condition(condition, context)).IsEqualTo(expected);
    }

    [Test]
    public async Task Each_channel_follows_its_own_condition_and_switch()
    {
        var settings = With("Online", "Friends") with
        {
            DesktopToast = "Game Closed", BrowserToast = "Never", NotificationTts = "Inside VR", OverlayToast = "Game Running",
            XsNotifications = false, OvrtHudNotifications = false, OvrtWristNotifications = false, OverlayNotifications = true,
        };
        var decision = NotificationDecider.Decide(Event("Online"), settings, Context(friend: true));
        await Assert.That(decision.Channels.Order().ToArray()).IsEquivalentTo(new[] { "overlay", "webhook", "wrist" });

        // The AFK rule: a desktop toast anyway while the headset is off in VR.
        var afk = NotificationDecider.Decide(Event("Online"), settings with { AfkDesktopToast = true }, Context(friend: true, change: c => c with { HmdAfk = true }));
        await Assert.That(afk.Goes("desktop")).IsTrue();
        var afkOnDesktop = NotificationDecider.Decide(Event("Online"), settings with { AfkDesktopToast = true }, Context(friend: true, change: c => c with { HmdAfk = true, GameNoVr = true }));
        await Assert.That(afkOnDesktop.Goes("desktop")).IsFalse();
    }

    [Test]
    public async Task A_friend_travelling_elsewhere_is_only_pinned_on_the_wrist()
    {
        var e = Event("OnPlayerJoining") with { TravelingElsewhere = true, Location = "wrld_1:2~private(usr_x)", WorldName = "Club" };
        var decision = NotificationDecider.Decide(e, With("OnPlayerJoining", "Friends"), Context(friend: true));
        await Assert.That(decision.Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });
        await Assert.That(decision.Message!.Body).IsEqualTo("is traveling to Club invite");
    }

    [Test]
    public async Task The_wording_is_the_originals()
    {
        (string Title, string Body, string Text) Words(NotificationEvent e)
        {
            var message = NotificationDecider.Decide(e, With(e.Kind, NotificationKinds.ByKey[e.Kind].Scopes[^1]), Context(friend: true, favorite: true)).Message!;
            return (message.Title, message.Body, message.Text);
        }

        await Assert.That(Words(Event("OnPlayerJoined"))).IsEqualTo(("Alice", "has joined", "Alice has joined"));
        await Assert.That(Words(Event("BlockedOnPlayerLeft"))).IsEqualTo(("Alice", "Blocked user has left", "Blocked user Alice has left"));
        await Assert.That(Words(Event("Online"))).IsEqualTo(("Alice", "has logged in", "Alice has logged in"));
        await Assert.That(Words(Event("Online") with { Location = "wrld_1:1~hidden(usr_x)", WorldName = "Home" })).IsEqualTo(("Alice", "has logged in to Home friends+", "Alice has logged in to Home friends+"));
        await Assert.That(Words(Event("Status") with { Status = "busy", StatusDescription = "afk" }).Body).IsEqualTo("status is now busy afk");
        await Assert.That(Words(Event("invite") with { Message = null, InviteMessage = "come over", DetailsWorldId = "wrld_1:1", DetailsWorldName = "Home" }).Body)
            .IsEqualTo("has invited you to Home public , come over");
        await Assert.That(Words(Event("requestInvite") with { Message = null }).Body).IsEqualTo("has requested an invite ");
        await Assert.That(Words(Event("DisplayName", name: "Alicia") with { PreviousDisplayName = "Alice" })).IsEqualTo(("Alice", "changed their name to Alicia", "Alice changed their name to Alicia"));
        await Assert.That(Words(Event("group.announcement") with { Title = null, Message = "Meeting" })).IsEqualTo(("Group Announcement", "Meeting", "Meeting"));
        await Assert.That(Words(Event("group.event.created") with { Title = "Party", Message = "at nine" })).IsEqualTo(("Party", "at nine", "Party at nine"));
        await Assert.That(Words(Event("groupChange") with { Message = "Role added" })).IsEqualTo(("Alice", "Role added", "Alice: Role added"));
        await Assert.That(Words(new NotificationEvent { Kind = "Event", CreatedAt = Now, Data = "Kicked" })).IsEqualTo(("Event", "Kicked", "Kicked"));
        await Assert.That(Words(new NotificationEvent { Kind = "PortalSpawn", CreatedAt = Now })).IsEqualTo(("", "User has spawned a portal", "User has spawned a portal"));
        await Assert.That(Words(Event("ChatBoxMessage") with { Text = "hi" }).Body).IsEqualTo("said: hi");
        await Assert.That(Words(new NotificationEvent { Kind = "Location", CreatedAt = Now, Location = "wrld_1:1~group(grp_1)~groupAccessType(plus)", WorldName = "Home", GroupName = "Club" }).Body)
            .IsEqualTo("Home groupPlus(Club)");
        await Assert.That(NotificationDecider.DisplayLocation("private", "x")).IsEqualTo("Private");
        await Assert.That(NotificationDecider.DisplayLocation("offline", "x")).IsEqualTo("Offline");
        await Assert.That(NotificationDecider.DisplayLocation("traveling", "x")).IsEqualTo("Traveling");
        await Assert.That(NotificationDecider.DisplayLocation("wrld_1:1~group(grp_1)", "Home")).IsEqualTo("Home group");
    }

    [Test]
    public async Task Speech_uses_the_nickname_when_there_is_one()
    {
        var decision = NotificationDecider.Decide(Event("OnPlayerJoined"), With("OnPlayerJoined", "Everyone"), Context(change: c => c with { Nickname = "Ali" }));
        await Assert.That(decision.Message!.Speech).IsEqualTo("Ali has joined");
        await Assert.That(decision.Message.Text).IsEqualTo("Alice has joined");
    }

    [Test]
    public async Task An_unknown_kind_goes_nowhere()
    {
        await Assert.That(NotificationDecider.Decide(Event("Avatar"), Open(), Context(friend: true, favorite: true)).Channels).IsEmpty();
        await Assert.That(NotificationDecider.Decide(Event("FriendRequest"), Open(), Context(friend: true, favorite: true)).Channels).IsEmpty();
    }

    [Test]
    public async Task A_browsers_settings_import_with_the_originals_upgrades()
    {
        var imported = NotificationSettingsStore.FromBrowser(new NotificationSettingsImport
        {
            Noty = new() { ["boop"] = "On", ["Online"] = "Friends", ["GPS"] = "Everyone", ["Nonsense"] = "On" },
            Wrist = new() { ["Location"] = "Off", ["OnPlayerJoined"] = "VIP" },
            Settings = new NotificationSettings { DesktopToast = "Always", NotificationTts = "Sometimes", NotificationTimeout = -5, Dnd = new DoNotDisturbSettings { Indefinite = true } },
        });
        foreach (var channel in NotificationChannels.Silenced)
        {
            // "boop" of On becomes Friends, as the original's initNotificationsSettings.
            await Assert.That(imported.Channels[channel]["boop"]).IsEqualTo("Friends");
            await Assert.That(imported.Channels[channel]["Online"]).IsEqualTo("Friends");
            // Not an option of GPS: its default.
            await Assert.That(imported.Channels[channel]["GPS"]).IsEqualTo("Off");
            await Assert.That(imported.Channels[channel].ContainsKey("Nonsense")).IsFalse();
            // A key the browser never stored takes its default.
            await Assert.That(imported.Channels[channel]["OnPlayerJoined"]).IsEqualTo("VIP");
        }
        await Assert.That(imported.Channels["wrist"]["Location"]).IsEqualTo("Off");
        await Assert.That(imported.Channels["wrist"]["OnPlayerJoined"]).IsEqualTo("VIP");
        await Assert.That(imported.Channels["wrist"]["Online"]).IsEqualTo("Friends");
        await Assert.That(imported.DesktopToast).IsEqualTo("Always");
        await Assert.That(imported.NotificationTts).IsEqualTo("Never");
        await Assert.That(imported.NotificationTimeout).IsEqualTo(0);
        await Assert.That(imported.Dnd.Indefinite).IsFalse();
        await Assert.That(NotificationSettingsStore.Validate(imported)).IsNull();
    }
}
