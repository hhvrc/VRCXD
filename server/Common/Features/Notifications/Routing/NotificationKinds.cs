using System.Collections.Frozen;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Notifications.Routing;

/// <summary>Where a notification can go.</summary>
public static class NotificationChannels
{
    /// <summary>The PC's desktop toast.</summary>
    public const string Desktop = "desktop";
    public const string XsOverlay = "xsOverlay";
    /// <summary>OVR Toolkit, on its HUD, its wrist or both.</summary>
    public const string OvrToolkit = "ovrToolkit";
    /// <summary>The agent's own SteamVR overlay (the original's overlayNotifications).</summary>
    public const string Overlay = "overlay";
    public const string Tts = "tts";
    /// <summary>The wrist overlay's feed.</summary>
    public const string Wrist = "wrist";
    /// <summary>An open page's own toast.</summary>
    public const string Browser = "browser";
    /// <summary>The account's webhook.</summary>
    public const string Webhook = "webhook";
    /// <summary>
    /// The notification alarm an open page plays (the original's sharedFeedFilters.alarm and
    /// playNotyAlarm): a sound for the kinds picked, with gates of its own in place of playNoty's.
    /// </summary>
    public const string Alarm = "alarm";

    public static readonly string[] All = [Desktop, XsOverlay, OvrToolkit, Overlay, Tts, Wrist, Browser, Webhook, Alarm];

    /// <summary>
    /// The channels Do Not Disturb silences as playNoty's busy check does: everything that toasts,
    /// speaks or posts. The wrist feed is a list, and keeps filling. The alarm is not among them:
    /// it has playNotyAlarm's rules, which a busy status does not stop.
    /// </summary>
    public static readonly string[] Silenced = [Desktop, XsOverlay, OvrToolkit, Overlay, Tts, Browser, Webhook];
}

public static class NotificationScopes
{
    public const string Off = "Off";
    public const string On = "On";
    /// <summary>Favorite friends.</summary>
    public const string Vip = "VIP";
    public const string Friends = "Friends";
    public const string Everyone = "Everyone";
}

/// <summary>
/// Which of the original's queues an event kind goes through. They read a scope differently
/// (legacy/src/stores/notification/index.js: queueFeedNoty, queueGameLogNoty,
/// queueNotificationNoty, queueFriendLogNoty).
/// </summary>
public enum NotificationSource
{
    Feed,
    GameLog,
    Notification,
    FriendLog,
}

/// <summary>
/// One event kind of the original's filter table: its key, the scopes its options allow, and its
/// defaults in the notification column (<see cref="Toast"/>) and the wrist column.
/// </summary>
public sealed record NotificationKind(string Key, string[] Scopes, NotificationSource Source, string Toast, string WristDefault, bool WristOnly = false);

/// <summary>
/// The original's filter table, legacy/src/shared/constants/feedFilters.js: feedFiltersOptions
/// (the kinds and the scopes each one's options allow, the Photon kinds included) and
/// sharedFeedFiltersDefaults (the noty and wrist defaults). The original has two columns, noty for
/// everything that pops up or speaks and wrist for the wrist feed; here every channel has a column
/// of its own, and each takes the noty column's options and defaults except the wrist's. The
/// alarm column is the original's third: the noty column's options, and Off for every kind. The
/// kinds and scopes are held to Common/Protos/notification-kinds.json, as the client's dialogs are.
/// </summary>
public static class NotificationKinds
{
    private static readonly string[] Vf = [NotificationScopes.Off, NotificationScopes.Vip, NotificationScopes.Friends];
    private static readonly string[] Vfe = [NotificationScopes.Off, NotificationScopes.Vip, NotificationScopes.Friends, NotificationScopes.Everyone];
    private static readonly string[] OnOff = [NotificationScopes.Off, NotificationScopes.On];

    private const string Off = NotificationScopes.Off, On = NotificationScopes.On, Vip = NotificationScopes.Vip, Friends = NotificationScopes.Friends, Everyone = NotificationScopes.Everyone;

    public static readonly NotificationKind[] All =
    [
        // The wrist's own row: the account's instance changes ("Self Location").
        new("Location", OnOff, NotificationSource.GameLog, Off, On, WristOnly: true),
        new("OnPlayerJoining", Vf, NotificationSource.Feed, Vip, Friends),
        new("OnPlayerJoined", Vfe, NotificationSource.GameLog, Vip, Everyone),
        new("OnPlayerLeft", Vfe, NotificationSource.GameLog, Vip, Everyone),
        new("Online", Vf, NotificationSource.Feed, Vip, Friends),
        new("Offline", Vf, NotificationSource.Feed, Vip, Friends),
        new("GPS", Vf, NotificationSource.Feed, Off, Friends),
        new("Status", Vf, NotificationSource.Feed, Off, Friends),
        // A friend's bio changed (upstream 8be7d6ce): Off in every column, the wrist's too.
        new("Bio", Vf, NotificationSource.Feed, Off, Off),
        new("invite", Vf, NotificationSource.Notification, Friends, Friends),
        new("requestInvite", Vf, NotificationSource.Notification, Friends, Friends),
        new("inviteResponse", Vf, NotificationSource.Notification, Friends, Friends),
        new("requestInviteResponse", Vf, NotificationSource.Notification, Friends, Friends),
        new("boop", Vf, NotificationSource.Notification, Friends, Friends),
        new("friendRequest", OnOff, NotificationSource.Notification, On, On),
        new("Friend", OnOff, NotificationSource.FriendLog, On, On),
        new("Unfriend", OnOff, NotificationSource.FriendLog, On, On),
        new("DisplayName", Vf, NotificationSource.FriendLog, Vip, Friends),
        new("TrustLevel", Vf, NotificationSource.FriendLog, Vip, Friends),
        new("groupChange", OnOff, NotificationSource.Notification, On, On),
        new("group.announcement", OnOff, NotificationSource.Notification, On, On),
        new("group.event.created", OnOff, NotificationSource.Notification, On, On),
        new("group.event.starting", OnOff, NotificationSource.Notification, On, On),
        new("group.informative", OnOff, NotificationSource.Notification, On, On),
        new("group.invite", OnOff, NotificationSource.Notification, On, On),
        new("group.joinRequest", OnOff, NotificationSource.Notification, Off, On),
        new("group.transfer", OnOff, NotificationSource.Notification, On, On),
        new("group.queueReady", OnOff, NotificationSource.Notification, On, On),
        new("instance.closed", OnOff, NotificationSource.Notification, On, On),
        new("VideoPlay", OnOff, NotificationSource.GameLog, Off, On),
        new("Event", OnOff, NotificationSource.GameLog, On, On),
        new("External", OnOff, NotificationSource.GameLog, On, On),
        new("BlockedOnPlayerJoined", Vfe, NotificationSource.GameLog, Off, Off),
        new("BlockedOnPlayerLeft", Vfe, NotificationSource.GameLog, Off, Off),
        new("MutedOnPlayerJoined", Vfe, NotificationSource.GameLog, Off, Off),
        new("MutedOnPlayerLeft", Vfe, NotificationSource.GameLog, Off, Off),
        new("AvatarChange", Vfe, NotificationSource.GameLog, Off, Everyone),
        // photonFeedFiltersOptions: what the Photon logger on the PC reports.
        new("PortalSpawn", Vfe, NotificationSource.GameLog, Everyone, Everyone),
        new("ChatBoxMessage", Vfe, NotificationSource.GameLog, Off, Off),
        new("Blocked", OnOff, NotificationSource.GameLog, Off, On),
        new("Unblocked", OnOff, NotificationSource.GameLog, Off, On),
        new("Muted", OnOff, NotificationSource.GameLog, Off, On),
        new("Unmuted", OnOff, NotificationSource.GameLog, Off, On),
    ];

    public static readonly FrozenDictionary<string, NotificationKind> ByKey = All.ToFrozenDictionary(k => k.Key, StringComparer.Ordinal);

    /// <summary>The original's When-to-show choices (playNoty's notiConditions).</summary>
    public static readonly string[] Conditions = ["Never", "Desktop Mode", "Inside VR", "Outside VR", "Game Running", "Game Closed", "Always"];

    /// <summary>The kinds a channel has a scope for: all of them on the wrist, all but Self Location elsewhere.</summary>
    public static IEnumerable<NotificationKind> For(string channel) =>
        channel == NotificationChannels.Wrist ? All : All.Where(k => !k.WristOnly);

    public static string Default(NotificationKind kind, string channel) =>
        channel == NotificationChannels.Wrist ? kind.WristDefault : channel == NotificationChannels.Alarm ? NotificationScopes.Off : kind.Toast;

    /// <summary>One channel's column with the original's defaults.</summary>
    public static Dictionary<string, string> DefaultColumn(string channel) =>
        For(channel).ToDictionary(k => k.Key, k => Default(k, channel), StringComparer.Ordinal);

    /// <summary>What an account with nothing saved has: the original's defaults in every column.</summary>
    public static NotificationSettings Defaults() => new()
    {
        Channels = NotificationChannels.All.ToDictionary(c => c, DefaultColumn, StringComparer.Ordinal),
    };
}
