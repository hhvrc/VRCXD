using VRCX.Common.Services.Automation;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Notifications.Routing;

/// <summary>
/// Something that happened, in the shape the original's notification rows have: a feed, game log,
/// notification or friend log entry with its type (<see cref="Kind"/>) and created_at.
/// </summary>
public sealed record NotificationEvent
{
    /// <summary>The original's entry type: a key of <see cref="NotificationKinds"/>.</summary>
    public required string Kind { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public string? UserId { get; init; }
    public string? DisplayName { get; init; }
    public string? PreviousDisplayName { get; init; }
    public string? SenderUsername { get; init; }
    public string? Location { get; init; }
    public string? WorldName { get; init; }
    public string? GroupName { get; init; }
    public string? Status { get; init; }
    public string? StatusDescription { get; init; }
    public string? PreviousStatus { get; init; }
    public string? TrustLevel { get; init; }
    public string? PreviousTrustLevel { get; init; }
    public string? Title { get; init; }
    public string? Message { get; init; }
    /// <summary>A notification's details: where an invite leads and what was written with it.</summary>
    public string? DetailsWorldId { get; init; }
    public string? DetailsWorldName { get; init; }
    public string? InviteMessage { get; init; }
    public string? RequestMessage { get; init; }
    public string? ResponseMessage { get; init; }
    /// <summary>A game log event's or an avatar change's text.</summary>
    public string? Data { get; init; }
    /// <summary>Whether an avatar changed into is public or private, when the Photon stream told; the game log does not.</summary>
    public string? ReleaseStatus { get; init; }
    /// <summary>A chatbox message's text.</summary>
    public string? Text { get; init; }
    public string? VideoName { get; init; }
    public string? ImageUrl { get; init; }
    /// <summary>
    /// A friend on the way to an instance other than the account's: only the wrist pins it, as the
    /// original's rebuildOnPlayerJoining, with <see cref="Location"/> as where they are going.
    /// </summary>
    public bool TravelingElsewhere { get; init; }
    /// <summary>The Send Test Notification button: past the busy, once-only and freshness rules, as the original's testNotification.</summary>
    public bool Forced { get; init; }
}

/// <summary>What the decision is made against besides the settings. Everything is a fact the caller read; nothing is looked up here.</summary>
public sealed record NotificationContext
{
    public required DateTimeOffset Now { get; init; }
    public required string AccountId { get; init; }
    public string AccountDisplayName { get; init; } = "";
    /// <summary>The account's own VRChat status ("busy" is its Do Not Disturb).</summary>
    public string AccountStatus { get; init; } = "";
    /// <summary>The account's friends are known (the original's watchState.isFriendsLoaded).</summary>
    public bool FriendsLoaded { get; init; } = true;
    /// <summary>The event's user is a friend, and a favorite friend, of the account.</summary>
    public bool IsFriend { get; init; }
    public bool IsFavorite { get; init; }
    /// <summary>Whether the user is a favorite on each channel with favorite groups of its own; the others go by <see cref="IsFavorite"/>.</summary>
    public IReadOnlyDictionary<string, bool>? ChannelFavorites { get; init; }
    /// <summary>When the account's game entered its instance (the original's lastLocation.date).</summary>
    public DateTimeOffset? EnteredAt { get; init; }
    /// <summary>When the account's game began leaving for another instance (lastLocationDestinationTime).</summary>
    public DateTimeOffset? LeavingAt { get; init; }
    public bool GameRunning { get; init; }
    public bool SteamVrRunning { get; init; }
    /// <summary>The game runs in desktop mode.</summary>
    public bool GameNoVr { get; init; }
    public bool HmdAfk { get; init; }
    /// <summary>The created_at of the last notification played under this event's <see cref="NotificationDecider.DedupeKey"/>, if any within the last minute.</summary>
    public DateTimeOffset? LastPlayedAt { get; init; }
    /// <summary>When the account's alarm last sounded (the original's lastAlarmAt), if it has.</summary>
    public DateTimeOffset? LastAlarmAt { get; init; }
    public DateTimeOffset? LastWatchAt { get; init; }
    /// <summary>The first line of the account's memo on the user, for speech.</summary>
    public string? Nickname { get; init; }

    /// <summary>Whether the event's user is a favorite as <paramref name="channel"/> counts them.</summary>
    public bool IsFavoriteOn(string channel) => ChannelFavorites is not null && ChannelFavorites.TryGetValue(channel, out var own) ? own : IsFavorite;
}

/// <summary>A notification's text in each form a channel wants.</summary>
/// <param name="Title">The toast's title: usually who.</param>
/// <param name="Body">The toast's body: what happened.</param>
/// <param name="Text">One line, as XSOverlay and OVR Toolkit show it (toNotificationText).</param>
/// <param name="Speech">The line as spoken, with the nickname in place of the name when there is one.</param>
public sealed record NotificationMessage(string Title, string Body, string Text, string Speech);

/// <summary>
/// The channels an event goes to and what they show. <see cref="Played"/> is the once-only key to
/// remember with the event's created_at (the original's notyMap), set whenever the event got as
/// far as playNoty's once-only check, also when no channel's own condition let it through.
/// </summary>
public sealed record NotificationDecision(IReadOnlySet<string> Channels, NotificationMessage? Message, string? Played)
{
    public static readonly NotificationDecision None = new(new HashSet<string>(), null, null);
    public bool DesktopWatch { get; init; }
    public bool WatchOnlySpeech { get; init; }
    public bool Goes(string channel) => Channels.Contains(channel);
}

/// <summary>
/// Decides where an event is shown: the original's notification rules as one function of the
/// event, the account's settings and what is known of the moment. No IO.
/// <para>
/// It is the original's four queues and what they lead to
/// (legacy/src/stores/notification/index.js: queueFeedNoty, queueGameLogNoty,
/// queueNotificationNoty, queueFriendLogNoty, then playFilteredNoty's playNoty and playNotyAlarm) and the wrist feed's addEntry,
/// moderationAgainstCheck and rebuildOnPlayerJoining (legacy/src/stores/sharedFeed.js). The
/// original has one scope per kind for everything that pops up; here each channel has its own, so
/// a queue's rule is asked once per channel.
/// </para>
/// </summary>
public static class NotificationDecider
{
    /// <summary>playNoty: nothing older than this is played, and a once-only entry is forgotten after it.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(1);
    /// <summary>queueGameLogNoty: joins this soon after the account entered an instance are the people already there.</summary>
    public static readonly TimeSpan JoinQuiet = TimeSpan.FromSeconds(30);
    /// <summary>queueGameLogNoty: leaves this soon after the account began leaving are its own departure.</summary>
    public static readonly TimeSpan LeaveQuiet = TimeSpan.FromSeconds(5);
    /// <summary>playNotyAlarm: the alarm sounds at most once in this long.</summary>
    public static readonly TimeSpan AlarmThrottle = TimeSpan.FromSeconds(2);

    /// <summary>Whether Do Not Disturb holds at <paramref name="now"/>: turned on (for a time or until turned off), or the account's status says so and the setting follows it.</summary>
    public static bool DoNotDisturb(DoNotDisturbSettings dnd, string accountStatus, DateTimeOffset now) =>
        Explicit(dnd, now) || (dnd.FollowStatus && accountStatus == "busy");

    /// <summary>Do Not Disturb as turned on by the user, the status aside.</summary>
    public static bool Explicit(DoNotDisturbSettings dnd, DateTimeOffset now) => dnd.Indefinite || dnd.Until > now;

    /// <summary>The name a notification is about, as playNoty picks it for its once-only key.</summary>
    public static string NameOf(NotificationEvent e) =>
        e.Kind == "DisplayName" && !string.IsNullOrEmpty(e.PreviousDisplayName) ? e.PreviousDisplayName
        : !string.IsNullOrEmpty(e.DisplayName) ? e.DisplayName
        : e.SenderUsername ?? "";

    /// <summary>playNoty's notyId: the same type and name plays once per created_at. Null for an event with no name, which is not held back.</summary>
    public static string? DedupeKey(NotificationEvent e) => NameOf(e) is { Length: > 0 } name ? $"{e.Kind},{name}" : null;

    public static NotificationDecision Decide(NotificationEvent e, NotificationSettings settings, NotificationContext context)
    {
        if (!NotificationKinds.ByKey.TryGetValue(e.Kind, out var kind)) return NotificationDecision.None;
        // queueFeedNoty and addEntry both: hidePrivateFromFeed drops a move to a private instance everywhere.
        if (settings.HidePrivateFromFeed && e.Kind == "GPS" && e.Location == "private") return NotificationDecision.None;

        var channels = new HashSet<string>(StringComparer.Ordinal);
        if (Wrist(e, kind, settings, context)) channels.Add(NotificationChannels.Wrist);

        string? played = null;
        var watch = false;
        var watchOnly = false;
        if (!e.TravelingElsewhere && Queued(e, kind, context))
        {
            var wanted = NotificationChannels.Silenced.Where(c => ScopePasses(settings, c, kind, context)).ToList();
            watch = Watch(e, settings, context);
            watchOnly = watch && !wanted.Contains(NotificationChannels.Tts);
            if (watchOnly) wanted.Add(NotificationChannels.Tts);
            if (wanted.Count > 0 && Plays(e, settings, context, out played))
                channels.UnionWith(wanted.Where(c => ConditionMet(c, settings, context)));
            // playFilteredNoty: the alarm column is asked the queue's same rule beside the noty
            // column, and neither answer depends on the other.
            if (ScopePasses(settings, NotificationChannels.Alarm, kind, context) && Alarms(e, settings, context))
                channels.Add(NotificationChannels.Alarm);
        }

        if (channels.Count == 0) return new NotificationDecision(channels, null, played);
        return new NotificationDecision(channels, Render(e, context), played)
        {
            DesktopWatch = watch && channels.Contains(NotificationChannels.Tts),
            WatchOnlySpeech = watchOnly && channels.Contains(NotificationChannels.Tts),
        };
    }

    private static bool Watch(NotificationEvent e, NotificationSettings settings, NotificationContext context)
    {
        if (!context.IsFriend || e.UserId is null || e.Forced || settings.SpeechWatches is not { Length: > 0 }
            || !settings.SpeechWatches.Any(w => w.UserId == e.UserId && w.Kind == e.Kind)
            || context.Now - context.LastWatchAt < TimeSpan.FromSeconds(settings.SpeechWatchCooldownSeconds)) return false;

        var start = settings.SpeechWatchQuietStart;
        var end = settings.SpeechWatchQuietEnd;
        if (start == end) return true;
        if (!TimeZoneInfo.TryFindSystemTimeZoneById(settings.SpeechWatchTimeZone, out var zone)) return false;
        var hour = TimeZoneInfo.ConvertTime(context.Now, zone).Hour;
        return start < end ? hour < start || hour >= end : hour >= end && hour < start;
    }

    private static string Scope(NotificationSettings settings, string channel, NotificationKind kind) =>
        settings.Channels.GetValueOrDefault(channel)?.GetValueOrDefault(kind.Key) ?? NotificationKinds.Default(kind, channel);

    /// <summary>
    /// How each queue reads a scope. The notification and friend log queues let Friends through for
    /// anyone (the sender of an invite need not be a friend to be worth hearing of); the feed queue
    /// knows no On; the game log queue takes all five.
    /// </summary>
    private static bool ScopePasses(NotificationSettings settings, string channel, NotificationKind kind, NotificationContext context)
    {
        var scope = Scope(settings, channel, kind);
        if (scope == NotificationScopes.Vip) return context.IsFavoriteOn(channel);
        return kind.Source switch
        {
            NotificationSource.Feed => scope == NotificationScopes.Everyone || (scope == NotificationScopes.Friends && context.IsFriend),
            NotificationSource.GameLog => scope is NotificationScopes.On or NotificationScopes.Everyone || (scope == NotificationScopes.Friends && context.IsFriend),
            _ => scope is NotificationScopes.On or NotificationScopes.Friends,
        };
    }

    /// <summary>queueGameLogNoty's own drops, before any scope is asked. The other queues have none for the kinds that reach here.</summary>
    private static bool Queued(NotificationEvent e, NotificationKind kind, NotificationContext context)
    {
        if (kind.Source != NotificationSource.GameLog) return true;
        // Self Location is a wrist row only: the notification column has no option for it.
        if (kind.WristOnly) return false;
        // "remove join/leave notifications when switching worlds": only the plain join is held back
        // on entering (the blocked and muted joins are commented out there), all three leaves on leaving.
        if (e.Kind == "OnPlayerJoined" && context.EnteredAt is { } entered && e.CreatedAt <= entered + JoinQuiet) return false;
        if (e.Kind is "OnPlayerLeft" or "BlockedOnPlayerLeft" or "MutedOnPlayerLeft" && context.LeavingAt is { } leaving && e.CreatedAt <= leaving + LeaveQuiet) return false;
        // "skip video without name"
        if (e.Kind == "VideoPlay") return !string.IsNullOrEmpty(e.VideoName);
        // "remove current user": the account's own joins and leaves are not news to it.
        return string.IsNullOrEmpty(e.DisplayName) || e.DisplayName != context.AccountDisplayName;
    }

    /// <summary>
    /// playNoty up to its conditions: Do Not Disturb (the original's busy check), the friends being
    /// known, the once-only map and the one-minute freshness. <paramref name="played"/> is the key
    /// to remember when the event got past the once-only check.
    /// </summary>
    private static bool Plays(NotificationEvent e, NotificationSettings settings, NotificationContext context, out string? played)
    {
        played = null;
        if (e.Forced) return true;
        if (DoNotDisturb(settings.Dnd, context.AccountStatus, context.Now) || !context.FriendsLoaded) return false;
        if (DedupeKey(e) is { } key)
        {
            // "don't play noty twice"
            if (context.LastPlayedAt is { } last && last >= e.CreatedAt) return false;
            played = key;
        }
        // "don't play noty if it's over 1min old"
        return e.CreatedAt >= context.Now - Freshness;
    }

    /// <summary>
    /// playNotyAlarm: only once the friends are known, for nothing over a minute old, and at most
    /// once in two seconds. It has no busy check, where playNoty has one: the alarm sounds whatever
    /// the account's status is, and has no once-only map and no When-to-show condition. Do Not
    /// Disturb as turned on here is VRCXD's own and the original has no rule for it; it means no
    /// sound at all, so it silences the alarm too. The Send Test Notification button goes
    /// straight to playNoty in the original, past playFilteredNoty, so it never sounds the alarm.
    /// </summary>
    private static bool Alarms(NotificationEvent e, NotificationSettings settings, NotificationContext context)
    {
        if (e.Forced || Explicit(settings.Dnd, context.Now) || !context.FriendsLoaded) return false;
        if (e.CreatedAt < context.Now - Freshness) return false;
        return context.LastAlarmAt is not { } last || context.Now - last >= AlarmThrottle;
    }

    /// <summary>playNoty's notiConditions, for one of the When-to-show settings.</summary>
    public static bool Condition(string condition, NotificationContext context) => condition switch
    {
        "Always" => true,
        "Inside VR" => context.SteamVrRunning,
        "Outside VR" => !context.SteamVrRunning,
        "Game Closed" => !context.GameRunning,
        "Game Running" => context.GameRunning,
        "Desktop Mode" => context.GameNoVr && context.GameRunning,
        _ => false,
    };

    private static bool ConditionMet(string channel, NotificationSettings settings, NotificationContext context) => channel switch
    {
        // The AFK rule: a desktop toast anyway while the headset is off in VR.
        NotificationChannels.Desktop => Condition(settings.DesktopToast, context)
            || (settings.AfkDesktopToast && context.HmdAfk && context.GameRunning && !context.GameNoVr),
        NotificationChannels.Browser => Condition(settings.BrowserToast, context),
        NotificationChannels.Tts => Condition(settings.NotificationTts, context),
        NotificationChannels.XsOverlay => settings.XsNotifications && Condition(settings.OverlayToast, context),
        NotificationChannels.OvrToolkit => (settings.OvrtHudNotifications || settings.OvrtWristNotifications) && Condition(settings.OverlayToast, context),
        NotificationChannels.Overlay => settings.OverlayNotifications && Condition(settings.OverlayToast, context),
        // A webhook has no game to be inside or outside of: the scope and the webhook's own switch decide.
        NotificationChannels.Webhook => true,
        _ => false,
    };

    /// <summary>
    /// The wrist feed. addEntry: never the account itself, then On or Everyone, Friends for a friend,
    /// VIP for a favorite (moderationAgainstCheck asks the same of the blocked and muted rows). A
    /// travelling friend is pinned by rebuildOnPlayerJoining instead: unless the scope is Off, or VIP
    /// and they are not a favorite.
    /// </summary>
    private static bool Wrist(NotificationEvent e, NotificationKind kind, NotificationSettings settings, NotificationContext context)
    {
        if (!string.IsNullOrEmpty(e.UserId) && e.UserId == context.AccountId) return false;
        var scope = Scope(settings, NotificationChannels.Wrist, kind);
        var favorite = context.IsFavoriteOn(NotificationChannels.Wrist);
        if (e.Kind == "OnPlayerJoining") return scope != NotificationScopes.Off && !(scope == NotificationScopes.Vip && !favorite);
        return scope is NotificationScopes.On or NotificationScopes.Everyone
            || (scope == NotificationScopes.Friends && context.IsFriend)
            || (scope == NotificationScopes.Vip && favorite);
    }

    private static NotificationMessage? Render(NotificationEvent e, NotificationContext context)
    {
        // playNoty: the title and message, or the text sent with an invite, a request or a response.
        var message = !string.IsNullOrEmpty(e.Title) ? $"{e.Title}, {e.Message}" : e.Message ?? "";
        foreach (var detail in new[] { e.InviteMessage, e.RequestMessage, e.ResponseMessage })
            if (detail is not null) message = $", {detail}";

        if (Message(e, message, null) is not { } shown) return null;
        // playNotyTTS: the nickname, else the name playNoty picked.
        var spoken = Message(e, message, !string.IsNullOrEmpty(context.Nickname) ? context.Nickname : NameOf(e)) ?? shown;
        return new NotificationMessage(shown.Title, shown.Body, Text(shown.Title, shown.Body, e.Kind), Text(spoken.Title, spoken.Body, e.Kind));
    }

    /// <summary>The fields beside the original Vr.vue minimal feed icons.</summary>
    public static (string Name, string Text) WristLabels(NotificationEvent e, NotificationMessage message)
    {
        var name = message.Title;
        var details = e.ResponseMessage ?? e.RequestMessage ?? e.InviteMessage ?? e.Message ?? "";
        return e.Kind switch
        {
            "Status" => (name, e.StatusDescription ?? ""),
            "DisplayName" => (name, e.DisplayName ?? ""),
            "TrustLevel" => (name, e.TrustLevel ?? ""),
            "PortalSpawn" when name.Length == 0 => ("", message.Body),
            "GPS" or "Location" or "PortalSpawn" or "OnPlayerJoining" when !string.IsNullOrEmpty(e.Location) =>
                (name, DisplayLocation(e.Location, e.WorldName, e.GroupName)),
            "Online" when !string.IsNullOrEmpty(e.WorldName) => (name, DisplayLocation(e.Location, e.WorldName, e.GroupName)),
            "invite" => (name, $"{DisplayLocation(e.DetailsWorldId, e.DetailsWorldName)} {details}".Trim()),
            "requestInvite" or "inviteResponse" or "requestInviteResponse" or "boop" or "groupChange" => (name, details),
            "VideoPlay" => (e.DisplayName ?? "", e.VideoName ?? ""),
            "AvatarChange" => (name, e.Data ?? ""),
            "ChatBoxMessage" => (name, e.Text ?? ""),
            "External" => (e.DisplayName ?? name, message.Body),
            "Event" or "instance.closed" => (message.Body, ""),
            _ when e.Kind.StartsWith("group.", StringComparison.Ordinal) => (message.Body, ""),
            _ => (name, ""),
        };
    }

    /// <summary>
    /// The place a wrist row names, as it reads in the row's text, with the region and the strict
    /// lock the original's VrLocation.vue draws around it. Empty for a row that names none.
    /// </summary>
    public static (string Label, string Region, bool Strict) WristPlace(NotificationEvent e)
    {
        var (tag, world, group) = e.Kind switch
        {
            "GPS" or "Location" => (e.Location, e.WorldName, e.GroupName),
            // On the way here is only "is joining"; the original names the place of the others.
            "OnPlayerJoining" when e.TravelingElsewhere => (e.Location, e.WorldName, e.GroupName),
            "Online" when !string.IsNullOrEmpty(e.WorldName) => (e.Location, e.WorldName, e.GroupName),
            "PortalSpawn" when !string.IsNullOrEmpty(e.DisplayName) => (e.Location, e.WorldName, e.GroupName),
            "invite" => (e.DetailsWorldId, e.DetailsWorldName, null),
            _ => (null, null, (string?)null),
        };
        if (string.IsNullOrEmpty(tag)) return ("", "", false);
        var (region, strict) = InstanceMarks(tag);
        return (DisplayLocation(tag, world, group), region, strict);
    }

    /// <summary>VrLocation.vue's flag and lock: an instance whose tag names no region is in the US.</summary>
    public static (string Region, bool Strict) InstanceMarks(string? tag)
    {
        var parsed = VrchatLocation.Parse(tag);
        if (parsed.InstanceId.Length == 0) return ("", parsed.Strict);
        return (string.IsNullOrEmpty(parsed.Region) ? "us" : parsed.Region, parsed.Strict);
    }

    /// <summary>The original's displayLocation (legacy/src/shared/utils/locationParser.js).</summary>
    public static string DisplayLocation(string? location, string? worldName, string? groupName = null)
    {
        // No location at all is not "offline": the original's parser leaves it as the world name.
        if (string.IsNullOrEmpty(location)) return worldName ?? "";
        var parsed = VrchatLocation.Parse(location);
        if (parsed.IsOffline) return "Offline";
        if (parsed.IsPrivate) return "Private";
        if (parsed.IsTraveling) return "Traveling";
        var name = worldName ?? "";
        if (parsed.WorldId.Length == 0) return name;
        // The original's accessTypeName: the access type as the location tag spells it.
        var key = AccountAutomation.InstanceTypeKey(parsed);
        var access = key == "groupOnly" ? "group" : key;
        if (!string.IsNullOrEmpty(groupName)) return $"{name} {access}({groupName})";
        return parsed.InstanceId.Length > 0 ? $"{name} {access}" : name;
    }

    /// <summary>The original's getNotificationMessage (legacy/src/shared/utils/notificationMessage.js). Null for a type it has no words for.</summary>
    public static (string Title, string Body)? Message(NotificationEvent e, string message, string? nameOverride)
    {
        var over = string.IsNullOrEmpty(nameOverride) ? null : nameOverride;
        var name = over ?? e.DisplayName ?? "";
        var sender = over ?? e.SenderUsername ?? "";
        string At() => DisplayLocation(e.Location, e.WorldName, e.GroupName);
        string Titled(string fallback) => string.IsNullOrEmpty(e.Title) ? fallback : e.Title;
        return e.Kind switch
        {
            "Location" => ("", At()),
            "OnPlayerJoined" => (name, "has joined"),
            "OnPlayerLeft" => (name, "has left"),
            "OnPlayerJoining" => (name, e.TravelingElsewhere ? $"is traveling to {At()}" : "is joining"),
            "GPS" => (name, $"is in {At()}"),
            "Online" => string.IsNullOrEmpty(e.WorldName) ? (name, "has logged in") : (name, $"has logged in to {At()}"),
            "Offline" => (name, "has logged out"),
            "Status" => (name, $"status is now {e.Status} {e.StatusDescription}"),
            "Bio" => (name, "updated their bio"),
            "invite" => (sender, $"has invited you to {DisplayLocation(e.DetailsWorldId, e.DetailsWorldName)} {message}"),
            "requestInvite" => (sender, $"has requested an invite {message}"),
            "inviteResponse" => (sender, $"has responded to your invite {message}"),
            "requestInviteResponse" => (sender, $"has responded to your invite request {message}"),
            "friendRequest" => (sender, "has sent you a friend request"),
            "Friend" => (name, "is now your friend"),
            "Unfriend" => (name, "is no longer your friend"),
            "TrustLevel" => (name, $"Trust level is now {e.TrustLevel}"),
            "DisplayName" => (over ?? e.PreviousDisplayName ?? "", $"changed their name to {e.DisplayName}"),
            "boop" or "groupChange" => (sender, e.Message ?? ""),
            "group.announcement" => (Titled("Group Announcement"), e.Message ?? ""),
            "group.event.created" => (Titled("Group Event Created"), e.Message ?? ""),
            "group.event.starting" => (Titled("Group Event Starting"), e.Message ?? ""),
            "group.informative" => (Titled("Group Informative"), e.Message ?? ""),
            "group.invite" => (Titled("Group Invite"), e.Message ?? ""),
            "group.joinRequest" => (Titled("Group Join Request"), e.Message ?? ""),
            "group.transfer" => (Titled("Group Transfer Request"), e.Message ?? ""),
            "group.queueReady" => (Titled("Instance Queue Ready"), e.Message ?? ""),
            "instance.closed" => (Titled("Instance Closed"), e.Message ?? ""),
            "Event" => ("Event", e.Data ?? ""),
            "External" => ("External", e.Message ?? ""),
            // queueGameLogNoty's notyName: the video, with who asked for it.
            "VideoPlay" => ("Now playing", string.IsNullOrEmpty(e.DisplayName) ? e.VideoName ?? "" : $"{e.VideoName} ({e.DisplayName})"),
            "PortalSpawn" => name.Length > 0 ? (name, $"has spawned a portal to {At()}") : ("", "User has spawned a portal"),
            "AvatarChange" => (name, $"changed into avatar {e.Data}"),
            "ChatBoxMessage" => (name, $"said: {e.Text}"),
            "Blocked" => (name, "has blocked you"),
            "Unblocked" => (name, "has unblocked you"),
            "Muted" => (name, "has muted you"),
            "Unmuted" => (name, "has unmuted you"),
            "BlockedOnPlayerJoined" => (name, "Blocked user has joined"),
            "BlockedOnPlayerLeft" => (name, "Blocked user has left"),
            "MutedOnPlayerJoined" => (name, "Muted user has joined"),
            "MutedOnPlayerLeft" => (name, "Muted user has left"),
            _ => null,
        };
    }

    /// <summary>The original's toNotificationText: one line for speech and the overlays.</summary>
    public static string Text(string title, string body, string kind) => kind switch
    {
        "boop" or "group.announcement" or "group.informative" or "group.invite" or "group.joinRequest" or "group.transfer"
            or "group.queueReady" or "instance.closed" or "Event" or "External" => body,
        "groupChange" or "VideoPlay" => title.Length > 0 ? $"{title}: {body}" : body,
        "BlockedOnPlayerJoined" => $"Blocked user {title} has joined",
        "BlockedOnPlayerLeft" => $"Blocked user {title} has left",
        "MutedOnPlayerJoined" => $"Muted user {title} has joined",
        "MutedOnPlayerLeft" => $"Muted user {title} has left",
        _ => title.Length > 0 ? $"{title} {body}" : body,
    };
}
