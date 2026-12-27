using VRCX.Common.Features.Notifications.Routing;
using VRCX.Common.Features.Notifications.Webhooks;
using VRCX.Common.Services;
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

    [Test]
    public async Task Speech_watches_respect_friendship_dnd_expiry_cooldown_and_quiet_hours()
    {
        var settings = With("Online", "Off") with { SpeechWatches = [new("usr_alice", "Online")] };
        var friend = Context(friend: true);
        var e = Event("Online");
        var d = NotificationDecider.Decide(e, settings, friend);
        await Assert.That(d.DesktopWatch && d.WatchOnlySpeech && d.Goes(NotificationChannels.Tts)).IsTrue();
        var both = NotificationDecider.Decide(e, With("Online", "Friends") with { SpeechWatches = settings.SpeechWatches }, friend);
        await Assert.That(both.DesktopWatch && both.Goes(NotificationChannels.Tts)).IsTrue();
        await Assert.That(both.WatchOnlySpeech).IsFalse();
        await Assert.That(NotificationDecider.Decide(e, settings, Context()).DesktopWatch).IsFalse();
        await Assert.That(NotificationDecider.Decide(e with { UserId = "usr_other" }, settings, friend).DesktopWatch).IsFalse();
        await Assert.That(NotificationDecider.Decide(e, settings, friend with { LastWatchAt = Now.AddSeconds(-5) }).DesktopWatch).IsFalse();
        await Assert.That(NotificationDecider.Decide(e with { CreatedAt = Now.AddMinutes(-3) }, settings, friend).DesktopWatch).IsFalse();
        await Assert.That(NotificationDecider.Decide(e, settings with { NotificationTts = "Never" }, friend).DesktopWatch).IsFalse();
        await Assert.That(NotificationDecider.Decide(e, settings with { Dnd = settings.Dnd with { Indefinite = true } }, friend).DesktopWatch).IsFalse();
        foreach (var start in new[] { 8, 22 })
            await Assert.That(NotificationDecider.Decide(e, settings with { SpeechWatchQuietStart = start, SpeechWatchQuietEnd = 10 }, friend).DesktopWatch).IsFalse();
        await Assert.That(NotificationSettingsStore.Validate(settings)).IsNull();
        await Assert.That(NotificationSettingsStore.Validate(settings with { SpeechWatches = [new("usr_alice", "Other")] })).IsNotNull();
    }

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

    /// <summary>The kind's scope in every column but the alarm's, which stays Off unless a test asks (<see cref="Alarm"/>).</summary>
    private static NotificationSettings With(string kind, string scope) => Open(channels =>
    {
        foreach (var (channel, column) in channels)
            if (channel != NotificationChannels.Alarm && column.ContainsKey(kind)) column[kind] = scope;
    });

    /// <summary>The kind's scope in the alarm column only: every other column Off, so nothing else is on the kind's way.</summary>
    private static NotificationSettings Alarm(string kind, string scope) => Open(channels =>
    {
        foreach (var (channel, column) in channels)
            if (column.ContainsKey(kind)) column[kind] = channel == NotificationChannels.Alarm ? scope : "Off";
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
        await Assert.That(decision.Goes(NotificationChannels.Alarm)).IsFalse();

        // playFilteredNoty: the alarm column is read by the same queue's rule, on its own.
        var alarm = NotificationDecider.Decide(Event(kindKey), Alarm(kindKey, scope), Context(friend, favorite));
        await Assert.That(alarm.Goes(NotificationChannels.Alarm)).IsEqualTo(toast).Because($"alarm for {kindKey}={scope}, friend {friend}, favorite {favorite}");
        await Assert.That(NotificationChannels.Silenced.Any(alarm.Goes)).IsFalse();
        if (toast) await Assert.That(alarm.Message).IsNotNull();
    }

    // Friends in one favorites list should reach the desktop while the game is closed, without
    // everyone the other channels count as a favorite: each channel can have groups of its own.
    [Test, Issue(1930)]
    public async Task Issue_1930_each_channel_can_count_its_own_favorites()
    {
        // One kind of each queue, and the travelling friend the wrist pins.
        foreach (var kind in new[] { "Online", "OnPlayerJoined", "invite", "TrustLevel", "OnPlayerJoining" })
            foreach (var channel in NotificationChannels.All)
                foreach (var own in new[] { true, false })
                {
                    var settings = Open(channels =>
                    {
                        foreach (var column in channels.Values) column[kind] = "VIP";
                    });
                    var decision = NotificationDecider.Decide(Event(kind), settings,
                        Context(friend: true, favorite: !own, change: c => c with { ChannelFavorites = new Dictionary<string, bool> { [channel] = own } }));

                    foreach (var each in NotificationChannels.All)
                        await Assert.That(decision.Goes(each)).IsEqualTo(each == channel ? own : !own).Because($"{each} for {kind}, {channel} having its own");
                }

        // Only the Favorites scope asks: the others read as they did.
        var friends = NotificationDecider.Decide(Event("Online"), With("Online", "Friends"),
            Context(friend: true, favorite: true, change: c => c with { ChannelFavorites = new Dictionary<string, bool> { ["desktop"] = false } }));
        await Assert.That(friends.Goes(NotificationChannels.Desktop)).IsTrue();
    }

    [Test]
    public async Task A_channels_favorite_groups_are_checked_and_read_as_the_accounts_are()
    {
        static NotificationSettings Own(string channel, params string[] groups) => NotificationKinds.Defaults() with { FavoriteGroups = new() { [channel] = groups } };

        await Assert.That(NotificationSettingsStore.Validate(Own("desktop", "friend:group_0", "local:Close"))).IsNull();
        await Assert.That(NotificationSettingsStore.Validate(Own("alarm"))).IsNull();
        await Assert.That(NotificationSettingsStore.Validate(Own("pager", "friend:group_0"))!.Detail!).Contains("not a channel");
        foreach (var wrong in new[] { "group_0", "local:", "friend:", "" })
            await Assert.That(NotificationSettingsStore.Validate(Own("desktop", wrong))!.Detail!).Contains("not a favorite friend group");

        // Settings stored before there were any have none; an empty choice is kept apart from no choice.
        var before = System.Text.Json.JsonSerializer.Deserialize<NotificationSettings>("""{"channels":{}}""", System.Text.Json.JsonSerializerOptions.Web)!;
        await Assert.That(NotificationSettingsStore.Normalize(before).FavoriteGroups).IsEmpty();
        var none = System.Text.Json.JsonSerializer.Deserialize<NotificationSettings>("""{"favoriteGroups":{"tts":null,"alarm":[]}}""", System.Text.Json.JsonSerializerOptions.Web)!;
        await Assert.That(NotificationSettingsStore.Validate(none)).IsNull();
        await Assert.That(NotificationSettingsStore.Normalize(none).FavoriteGroups.Keys).IsEquivalentTo(new[] { "alarm" });

        // As FavoriteFriends.Ids: no group picked is every group, and a local group is not VRChat's of the same name.
        var remote = new FavoriteFriendMembership(Me, "usr_alice", "group_0", Local: false);
        await Assert.That(FavoriteFriends.Counts(remote, [])).IsTrue();
        await Assert.That(FavoriteFriends.Counts(remote, ["friend:group_0"])).IsTrue();
        await Assert.That(FavoriteFriends.Counts(remote, ["local:group_0", "friend:group_1"])).IsFalse();
        await Assert.That(FavoriteFriends.Counts(remote with { Local = true }, ["local:group_0"])).IsTrue();
        await Assert.That(FavoriteFriends.Counts(remote with { GroupName = null }, ["friend:group_0"])).IsFalse();
        await Assert.That(FavoriteFriends.Counts(remote with { GroupName = null }, [])).IsTrue();
    }

    [Test]
    public async Task A_change_of_the_webhooks_own_groups_is_a_change_of_its_filter()
    {
        static string Filters(params string[]? groups) => FeedDestination.Filters(NotificationKinds.Defaults() with { FavoriteGroups = groups is null ? [] : new() { ["webhook"] = groups } });

        await Assert.That(Filters(null)).IsEqualTo(FeedDestination.Filters(NotificationKinds.Defaults() with { FavoriteGroups = new() { ["desktop"] = ["local:Close"] } }));
        await Assert.That(Filters()).IsNotEqualTo(Filters(null));
        await Assert.That(Filters("local:Close")).IsNotEqualTo(Filters());
        await Assert.That(Filters("local:Close", "friend:group_0")).IsEqualTo(Filters("friend:group_0", "local:Close"));
    }

    // Friend log and moderation notices should reach SteamVR without a desktop toast.
    [Test, Issue(11)]
    public async Task Issue_11_friend_and_moderation_events_can_go_to_the_vr_overlay_alone()
    {
        foreach (var kind in new[] { "Friend", "Unfriend", "Blocked", "Unblocked", "Muted", "Unmuted" })
        {
            var settings = Open(channels =>
            {
                foreach (var (channel, column) in channels)
                    if (column.ContainsKey(kind)) column[kind] = channel == NotificationChannels.Overlay ? "On" : "Off";
            }, s => s with { OverlayNotifications = true, OverlayToast = "Inside VR" });
            var vr = Context(change: c => c with { SteamVrRunning = true });
            var notice = NotificationDecider.Decide(Event(kind), settings, vr);
            await Assert.That(notice.Goes(NotificationChannels.Overlay)).IsTrue().Because(kind);
            await Assert.That(notice.Goes(NotificationChannels.Desktop)).IsFalse();
            await Assert.That(NotificationDecider.Decide(Event(kind), settings, Context()).Goes(NotificationChannels.Overlay)).IsFalse();
        }
    }

    [Test]
    public async Task The_table_is_the_originals_kinds_scopes_and_defaults()
    {
        await Assert.That(NotificationKinds.All.Length).IsEqualTo(43);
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
        // Upstream 8be7d6ce: Bio is Off in the noty, wrist and alarm columns alike.
        await Assert.That(NotificationChannels.All.Select(c => defaults.Channels[c]["Bio"]).Distinct().ToArray()).IsEquivalentTo(new[] { "Off" });
        await Assert.That(defaults.Channels["desktop"].ContainsKey("Location")).IsFalse();
        // sharedFeedFiltersDefaults.alarm: the noty column's 42 kinds, every one Off.
        await Assert.That(defaults.Channels["alarm"].Count).IsEqualTo(42);
        await Assert.That(defaults.Channels["alarm"].Values.Distinct().ToArray()).IsEquivalentTo(new[] { "Off" });
        await Assert.That(defaults.Channels["alarm"].ContainsKey("Location")).IsFalse();
        await Assert.That((defaults.NotificationAlarmVolume, defaults.NotificationAlarmSound, defaults.NotificationAlarmRepeat)).IsEqualTo((100, "", false));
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

    [Test, Issue(1930)]
    public async Task Issue_1930_the_desktop_shows_only_favorites_while_the_game_is_closed_and_the_headset_everything_in_game()
    {
        var settings = Open(channels =>
        {
            channels["desktop"]["Online"] = "VIP";
            channels["desktop"]["Status"] = "Off";
            foreach (var kind in new[] { "Online", "Status" }) channels["xsOverlay"][kind] = "Friends";
        }) with { DesktopToast = "Game Closed", OverlayToast = "Game Running", XsNotifications = true };
        (bool Desktop, bool Headset) Goes(string kind, bool favorite, bool running)
        {
            var decision = NotificationDecider.Decide(Event(kind), settings, Context(friend: true, favorite: favorite, change: c => c with { GameRunning = running }));
            return (decision.Goes("desktop"), decision.Goes("xsOverlay"));
        }

        await Assert.That(Goes("Online", favorite: true, running: false)).IsEqualTo((true, false));
        await Assert.That(Goes("Online", favorite: false, running: false)).IsEqualTo((false, false));
        await Assert.That(Goes("Status", favorite: true, running: false)).IsEqualTo((false, false));
        await Assert.That(Goes("Online", favorite: false, running: true)).IsEqualTo((false, true));
        await Assert.That(Goes("Status", favorite: false, running: true)).IsEqualTo((false, true));
    }

    [Test]
    public async Task Do_not_disturb_for_a_time_silences_everything_but_the_wrist_until_it_ends()
    {
        var settings = With("OnPlayerJoined", "Everyone") with { Dnd = new DoNotDisturbSettings { Until = Now.AddHours(1) } };
        var during = NotificationDecider.Decide(Event("OnPlayerJoined"), settings, Context());
        await Assert.That(during.Channels.ToArray()).IsEquivalentTo(new[] { "wrist" });

        var after = NotificationDecider.Decide(Event("OnPlayerJoined", at: Now.AddHours(1)), settings, Context(change: c => c with { Now = Now.AddHours(1) }));
        await Assert.That(after.Channels.Order().ToArray()).IsEquivalentTo(NotificationChannels.Silenced.Append("wrist").Order().ToArray());
    }

    [Test]
    public async Task Do_not_disturb_until_turned_off_silences_everything_but_the_wrist()
    {
        var settings = With("invite", "Friends") with { Dnd = new DoNotDisturbSettings { Indefinite = true } };
        var decision = NotificationDecider.Decide(Event("invite"), settings, Context(friend: true, change: c => c with { Now = Now.AddYears(1) }) with { });
        await Assert.That(NotificationChannels.Silenced.Any(decision.Goes)).IsFalse();
        await Assert.That(NotificationDecider.Explicit(settings.Dnd, Now.AddYears(1))).IsTrue();
    }

    [Test, Issue(32)]
    public async Task Issue_32_a_busy_status_is_do_not_disturb_unless_the_setting_says_otherwise()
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
    public async Task The_alarm_sounds_through_a_busy_status_but_not_through_do_not_disturb_turned_on_here()
    {
        // playNotyAlarm has no busy check, where playNoty has one.
        var settings = Alarm("invite", "Friends");
        var busy = NotificationDecider.Decide(Event("invite"), settings, Context(status: "busy"));
        await Assert.That(busy.Channels.ToArray()).IsEquivalentTo(new[] { "alarm" });
        await Assert.That(busy.Played).IsNull();

        // VRCXD's own Do Not Disturb is no sound at all, for a time or until turned off.
        var timed = NotificationDecider.Decide(Event("invite"), settings with { Dnd = new DoNotDisturbSettings { Until = Now.AddMinutes(1) } }, Context());
        await Assert.That(timed.Channels).IsEmpty();
        var untilOff = NotificationDecider.Decide(Event("invite"), settings with { Dnd = new DoNotDisturbSettings { Indefinite = true } }, Context());
        await Assert.That(untilOff.Channels).IsEmpty();
        var ended = NotificationDecider.Decide(Event("invite"), settings with { Dnd = new DoNotDisturbSettings { Until = Now } }, Context());
        await Assert.That(ended.Goes("alarm")).IsTrue();
    }

    [Test]
    public async Task The_alarm_waits_for_the_friends_and_skips_what_is_over_a_minute_old()
    {
        var settings = Alarm("Online", "Friends");
        var early = NotificationDecider.Decide(Event("Online"), settings, Context(friend: true, change: c => c with { FriendsLoaded = false }));
        await Assert.That(early.Channels).IsEmpty();

        // playNotyAlarm: created_at before now - 60000 is skipped; exactly a minute old still sounds.
        var stale = NotificationDecider.Decide(Event("Online", at: Now.AddSeconds(-61)), settings, Context(friend: true));
        await Assert.That(stale.Channels).IsEmpty();
        var fresh = NotificationDecider.Decide(Event("Online", at: Now.AddSeconds(-60)), settings, Context(friend: true));
        await Assert.That(fresh.Goes("alarm")).IsTrue();
    }

    [Test]
    public async Task The_alarm_sounds_at_most_once_in_two_seconds()
    {
        var settings = Alarm("OnPlayerJoined", "Everyone");
        NotificationDecision At(double secondsSinceLast) =>
            NotificationDecider.Decide(Event("OnPlayerJoined"), settings, Context(change: c => c with { LastAlarmAt = Now.AddSeconds(-secondsSinceLast) }));

        await Assert.That(At(0).Goes("alarm")).IsFalse();
        await Assert.That(At(1.999).Goes("alarm")).IsFalse();
        await Assert.That(At(2).Goes("alarm")).IsTrue();
        // It has no once-only map: the same kind and name sounds again once the two seconds are over.
        var again = NotificationDecider.Decide(Event("OnPlayerJoined"), settings, Context(change: c => c with { LastAlarmAt = Now.AddSeconds(-3), LastPlayedAt = Now }));
        await Assert.That(again.Goes("alarm")).IsTrue();
    }

    [Test]
    public async Task The_alarm_follows_the_queues_own_drops_but_no_when_to_show_condition()
    {
        // queueGameLogNoty drops the joins of an instance just entered before playFilteredNoty is reached.
        var joins = Alarm("OnPlayerJoined", "Everyone");
        var arriving = NotificationDecider.Decide(Event("OnPlayerJoined"), joins, Context(change: c => c with { EnteredAt = Now.AddSeconds(-30) }));
        await Assert.That(arriving.Channels).IsEmpty();
        var own = NotificationDecider.Decide(Event("OnPlayerJoined", name: "Me", userId: null), joins, Context());
        await Assert.That(own.Channels).IsEmpty();
        // A friend on the way elsewhere is the wrist's alone.
        var travelling = NotificationDecider.Decide(Event("OnPlayerJoining") with { TravelingElsewhere = true }, Alarm("OnPlayerJoining", "Friends"), Context(friend: true));
        await Assert.That(travelling.Channels).IsEmpty();
        var hidden = NotificationDecider.Decide(Event("GPS") with { Location = "private" }, Alarm("GPS", "Friends") with { HidePrivateFromFeed = true }, Context(friend: true));
        await Assert.That(hidden.Channels).IsEmpty();

        // Every When-to-show on Never and the game closed: the alarm asks for none of them.
        var never = Alarm("Online", "Friends") with { DesktopToast = "Never", BrowserToast = "Never", NotificationTts = "Never", OverlayToast = "Never" };
        var decision = NotificationDecider.Decide(Event("Online"), never, Context(friend: true, change: c => c with { GameRunning = false }));
        await Assert.That(decision.Channels.ToArray()).IsEquivalentTo(new[] { "alarm" });
    }

    [Test]
    public async Task A_test_notification_never_sounds_the_alarm()
    {
        // The original's testNotification calls playNoty itself, past playFilteredNoty.
        var decision = NotificationDecider.Decide(new NotificationEvent { Kind = "Event", CreatedAt = Now, Data = "Test notification.", Forced = true }, Alarm("Event", "On"), Context());
        await Assert.That(decision.Goes("alarm")).IsFalse();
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

    [Test, Pr(84), Pr(102)]
    public async Task Pr_102_the_accounts_own_joins_are_not_announced_and_not_on_its_wrist()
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

    [Test, Pr(85)]
    public async Task Pr_85_a_move_to_a_private_instance_is_dropped_everywhere_when_private_is_hidden()
    {
        var settings = With("GPS", "Friends") with { HidePrivateFromFeed = true };
        var hidden = NotificationDecider.Decide(Event("GPS") with { Location = "private" }, settings, Context(friend: true));
        await Assert.That(hidden.Channels).IsEmpty();
        var shown = NotificationDecider.Decide(Event("GPS") with { Location = "wrld_1:1", WorldName = "Home" }, settings, Context(friend: true));
        await Assert.That(shown.Goes("wrist")).IsTrue();
        await Assert.That(shown.Message!.Body).IsEqualTo("is in Home public");
    }

    [Test, Issue(319)]
    [Arguments("Outside VR", false, false, false, true)]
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
    public async Task Issue_319_the_when_to_show_conditions_are_the_originals(string condition, bool game, bool steamVr, bool noVr, bool expected)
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

    [Test, Issue(207)]
    public async Task Issue_207_a_friend_travelling_elsewhere_is_only_pinned_on_the_wrist()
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
        await Assert.That(Words(Event("Bio"))).IsEqualTo(("Alice", "updated their bio", "Alice updated their bio"));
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
        // Filters from before the alarm column, and no queue ready switch: every alarm row Off.
        await Assert.That(imported.Channels["alarm"].Values.Distinct().ToArray()).IsEquivalentTo(new[] { "Off" });
    }

    [Test]
    public async Task The_queue_ready_alarm_switch_becomes_the_alarm_row_of_a_browsers_import()
    {
        // initSharedFeedFilters: no alarm column yet and VRCX_queueReadyAlarm on.
        var old = NotificationSettingsStore.FromBrowser(new NotificationSettingsImport { Noty = new() { ["Online"] = "Friends" }, Settings = new NotificationSettings { QueueReadyAlarm = true, NotificationAlarmVolume = 250, NotificationAlarmSound = @"C:\Sounds\ding.mp3" } });
        await Assert.That(old.Channels["alarm"]["group.queueReady"]).IsEqualTo("On");
        await Assert.That(old.Channels["alarm"].Count(row => row.Value != "Off")).IsEqualTo(1);
        // The noty column is not the alarm's.
        await Assert.That(old.Channels["alarm"]["Online"]).IsEqualTo("Off");
        await Assert.That(old.QueueReadyAlarm).IsNull();
        // A volume out of range is brought in, and a path on the PC the original ran on is not kept.
        await Assert.That((old.NotificationAlarmVolume, old.NotificationAlarmSound)).IsEqualTo((100, ""));

        // A browser that has the column already is past that upgrade: the switch is not read again.
        var current = NotificationSettingsStore.FromBrowser(new NotificationSettingsImport
        {
            Alarm = new() { ["invite"] = "VIP", ["GPS"] = "Everyone", ["Location"] = "On" },
            Settings = new NotificationSettings { QueueReadyAlarm = true, NotificationAlarmVolume = 40, NotificationAlarmRepeat = true },
        });
        await Assert.That(current.Channels["alarm"]["group.queueReady"]).IsEqualTo("Off");
        await Assert.That(current.Channels["alarm"]["invite"]).IsEqualTo("VIP");
        // Not an option of GPS, and Self Location is the wrist's own row.
        await Assert.That(current.Channels["alarm"]["GPS"]).IsEqualTo("Off");
        await Assert.That(current.Channels["alarm"].ContainsKey("Location")).IsFalse();
        await Assert.That(current.Channels["desktop"]["invite"]).IsEqualTo("Friends");
        await Assert.That((current.NotificationAlarmVolume, current.NotificationAlarmRepeat)).IsEqualTo((40, true));

        var off = NotificationSettingsStore.FromBrowser(new NotificationSettingsImport { Settings = new NotificationSettings { QueueReadyAlarm = false } });
        await Assert.That(off.Channels["alarm"]["group.queueReady"]).IsEqualTo("Off");
    }

    [Test]
    public async Task Settings_stored_before_the_alarm_column_keep_their_queue_ready_alarm()
    {
        // As the jsonb column holds them: every channel of the time, the switch, and no alarm column.
        var before = NotificationKinds.Defaults();
        before.Channels.Remove("alarm");
        var stored = System.Text.Json.JsonSerializer.Deserialize<NotificationSettings>(
            System.Text.Json.JsonSerializer.Serialize(before, System.Text.Json.JsonSerializerOptions.Web).Replace("{\"channels\"", "{\"queueReadyAlarm\":true,\"channels\""), System.Text.Json.JsonSerializerOptions.Web)!;
        await Assert.That(stored.QueueReadyAlarm == true).IsTrue();

        var read = NotificationSettingsStore.Normalize(stored);

        await Assert.That(read.Channels["alarm"]["group.queueReady"]).IsEqualTo("On");
        await Assert.That(read.Channels["alarm"].Count(row => row.Value != "Off")).IsEqualTo(1);
        await Assert.That(read.Channels["desktop"]["group.queueReady"]).IsEqualTo("On");
        await Assert.That((read.NotificationAlarmVolume, read.NotificationAlarmSound)).IsEqualTo((100, ""));
        // The switch is gone from what is written back.
        await Assert.That(read.QueueReadyAlarm).IsNull();
        await Assert.That(System.Text.Json.JsonSerializer.Serialize(read, System.Text.Json.JsonSerializerOptions.Web)).DoesNotContain("queueReadyAlarm");

        // The switch off, or an alarm column already there: nothing is turned on.
        var wasOff = NotificationSettingsStore.Normalize(stored with { QueueReadyAlarm = false });
        await Assert.That(wasOff.Channels["alarm"]["group.queueReady"]).IsEqualTo("Off");
        var turnedOffSince = NotificationSettingsStore.Normalize(NotificationKinds.Defaults() with { QueueReadyAlarm = true });
        await Assert.That(turnedOffSince.Channels["alarm"]["group.queueReady"]).IsEqualTo("Off");
    }

    [Test]
    public async Task The_alarm_volume_and_sound_name_are_checked()
    {
        await Assert.That(NotificationSettingsStore.Validate(NotificationKinds.Defaults() with { NotificationAlarmVolume = 0, NotificationAlarmSound = "ding.mp3" })).IsNull();
        await Assert.That(NotificationSettingsStore.Validate(NotificationKinds.Defaults() with { NotificationAlarmVolume = 101 })!.Detail!).Contains("notificationAlarmVolume");
        await Assert.That(NotificationSettingsStore.Validate(NotificationKinds.Defaults() with { NotificationAlarmVolume = -1 })!.Detail!).Contains("notificationAlarmVolume");
        await Assert.That(NotificationSettingsStore.Validate(NotificationKinds.Defaults() with { NotificationAlarmSound = new string('a', 256) })!.Detail!).Contains("notificationAlarmSound");
        // The alarm column takes the notification column's options, kind by kind.
        var settings = NotificationKinds.Defaults();
        settings.Channels["alarm"]["GPS"] = "Everyone";
        await Assert.That(NotificationSettingsStore.Validate(settings)!.Detail!).Contains("not a scope of GPS");
    }
}
