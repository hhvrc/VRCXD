namespace VRCX.Common.VrcxDb;

/// <summary>
/// What an account is notified about and where (a jsonb column on accounts, null until the account
/// has settings of its own). The original kept these in its config, and the web client in the
/// browser's localStorage; they live here so the server decides with no page open. The names are
/// the original's (legacy/src/stores/settings/notifications.js and wristOverlay.js).
/// </summary>
public sealed record NotificationSettings
{
    /// <summary>
    /// For each channel (<c>desktop</c>, <c>xsOverlay</c>, <c>ovrToolkit</c>, <c>overlay</c>,
    /// <c>tts</c>, <c>wrist</c>, <c>browser</c>, <c>webhook</c>) the scope of each event kind:
    /// Off, On, VIP, Friends or Everyone, as the original's filter table allows for that kind.
    /// </summary>
    public Dictionary<string, Dictionary<string, string>> Channels { get; init; } = [];

    /// <summary>When the PC shows a desktop toast: Never, Desktop Mode, Inside VR, Outside VR, Game Running, Game Closed or Always.</summary>
    public string DesktopToast { get; init; } = "Never";
    /// <summary>A desktop toast anyway while the headset is off in VR.</summary>
    public bool AfkDesktopToast { get; init; }
    /// <summary>When an open page shows its own toast; the same choices as <see cref="DesktopToast"/>.</summary>
    public string BrowserToast { get; init; } = "Never";
    /// <summary>When a notification is spoken.</summary>
    public string NotificationTts { get; init; } = "Never";
    /// <summary>Speak the first line of the user's memo in place of their name.</summary>
    public bool NotificationTtsNickName { get; init; }
    /// <summary>When XSOverlay, OVR Toolkit and the SteamVR overlay get notifications.</summary>
    public string OverlayToast { get; init; } = "Game Running";
    public bool XsNotifications { get; init; } = true;
    public bool OvrtHudNotifications { get; init; } = true;
    public bool OvrtWristNotifications { get; init; }
    /// <summary>The agent's own SteamVR HMD overlay.</summary>
    public bool OverlayNotifications { get; init; } = true;
    /// <summary>Send the user's picture along.</summary>
    public bool ImageNotifications { get; init; } = true;
    /// <summary>Milliseconds an overlay notification stays, as the original stores it.</summary>
    public int NotificationTimeout { get; init; } = 3000;
    /// <summary>0 to 100.</summary>
    public int NotificationOpacity { get; init; } = 100;
    /// <summary>Where the SteamVR overlay stacks its notifications (topCenter, bottomRight, ...).</summary>
    public string NotificationPosition { get; init; } = "topCenter";
    /// <summary>The SteamVR overlay's notifications in the dark theme.</summary>
    public bool OverlayDark { get; init; } = true;
    /// <summary>A chime in the open page when a queued instance is ready, whatever the filters say.</summary>
    public bool QueueReadyAlarm { get; init; }
    /// <summary>Friends moving to a private instance are left out of every channel.</summary>
    public bool HidePrivateFromFeed { get; init; }

    public WristOverlaySettings Wrist { get; init; } = new();
    public DoNotDisturbSettings Dnd { get; init; } = new();
}

/// <summary>How the wrist overlay is drawn (the original's wristOverlay settings).</summary>
public sealed record WristOverlaySettings
{
    public bool Background { get; init; }
    public bool HideDevices { get; init; }
    /// <summary>The bottom bar without labels.</summary>
    public bool Minimal { get; init; } = true;
    public bool CpuUsage { get; init; }
    /// <summary>Hides how long the game has run.</summary>
    public bool HideUptime { get; init; }
    public bool PcUptime { get; init; }
    /// <summary>The clock in 12-hour time.</summary>
    public bool Hour12 { get; init; }
}

/// <summary>
/// Do Not Disturb, VRCXD's own. While it is on, nothing is toasted, spoken or posted; the wrist
/// feed and the notification list still fill.
/// </summary>
public sealed record DoNotDisturbSettings
{
    /// <summary>On until turned off.</summary>
    public bool Indefinite { get; init; }
    /// <summary>On until this moment. Null, or in the past, is off.</summary>
    public DateTimeOffset? Until { get; init; }
    /// <summary>Turned off when the game starts on the account's PC.</summary>
    public bool EndOnGameStart { get; init; }
    /// <summary>
    /// When the game session it was turned on in started, null when no game ran: what
    /// <see cref="EndOnGameStart"/> compares with, so only a start after it was turned on ends it.
    /// </summary>
    public DateTimeOffset? GameStartedAt { get; init; }
    /// <summary>
    /// The account's own status of "do not disturb" (busy) counts as Do Not Disturb. On by default:
    /// the original's playNoty plays nothing while the status is busy.
    /// </summary>
    public bool FollowStatus { get; init; } = true;
}
