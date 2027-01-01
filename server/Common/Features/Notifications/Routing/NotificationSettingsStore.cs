using Microsoft.EntityFrameworkCore;
using VRCX.Common.Errors;
using VRCX.Common.Problems;
using VRCX.Common.Services;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Notifications.Routing;

/// <summary>
/// An account's notification settings as the API shows them. <see cref="Stored"/> is false while
/// the account has none of its own and <see cref="Settings"/> are the original's defaults: that is
/// when a browser offers what it kept in localStorage (<see cref="NotificationSettingsStore.ImportAsync"/>).
/// </summary>
public sealed record NotificationSettingsView(bool Stored, NotificationSettings Settings, bool DoNotDisturb);

/// <summary>
/// What a browser kept before the settings lived here: the original's sharedFeedFilters (its noty,
/// wrist and alarm columns) and the single settings beside them.
/// </summary>
public sealed record NotificationSettingsImport
{
    public Dictionary<string, string>? Noty { get; init; }
    public Dictionary<string, string>? Wrist { get; init; }
    /// <summary>Null when the browser's filters are from before the alarm column: its queue ready switch then decides the one row.</summary>
    public Dictionary<string, string>? Alarm { get; init; }
    /// <summary>The single settings; its channels and its Do Not Disturb are not read.</summary>
    public NotificationSettings? Settings { get; init; }
}

/// <summary>Turning Do Not Disturb on or off: <c>off</c>, <c>1h</c>, <c>3h</c> or <c>untilOff</c>.</summary>
public sealed record DoNotDisturbRequest(string Duration);

/// <summary>
/// The account's notification settings: read (the original's defaults for an account with none),
/// validated and saved, imported once from a browser, and Do Not Disturb turned on and off.
/// </summary>
public sealed class NotificationSettingsStore(VrcxContext db, TimeProvider time)
{
    /// <summary>The Noty layouts the SteamVR overlay's notifications can stack at.</summary>
    public static readonly string[] Positions =
        ["top", "topLeft", "topCenter", "topRight", "center", "centerLeft", "centerRight", "bottom", "bottomLeft", "bottomCenter", "bottomRight"];

    /// <summary>The longest an overlay notification may be asked to stay, in milliseconds.</summary>
    public const int MaxTimeout = 600_000;

    public const int MaxDesktopVoiceLength = 256;

    public async Task<Result<NotificationSettingsView>> GetAsync(string accountId, CancellationToken ct)
    {
        var account = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => new { a.NotificationSettings }).FirstOrDefaultAsync(ct);
        if (account is null) return AccountError.AccountNotFound;
        return View(account.NotificationSettings);
    }

    /// <summary>
    /// Replaces the account's settings with <paramref name="body"/> when every value is one the
    /// server accepts. A channel or kind left out takes its default. Whether Do Not Disturb is on
    /// is not changed here (<see cref="SetDoNotDisturbAsync"/>); its two options are.
    /// </summary>
    public async Task<Result<NotificationSettingsView>> SaveAsync(string accountId, NotificationSettings body, CancellationToken ct)
    {
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.UserId == accountId, ct);
        if (account is null) return AccountError.AccountNotFound;
        if (Validate(body) is { } problem) return problem;
        var keep = account.NotificationSettings?.HasDesktopAlarm == true &&
            account.NotificationSettings.NotificationAlarmSound == body.NotificationAlarmSound;
        if (body.DesktopAlarmPcm is not null || (!keep && account.NotificationSettings?.HasDesktopAlarm == true))
        {
            var sound = await db.DesktopAlarms.FindAsync([accountId], ct);
            keep = body.DesktopAlarmPcm is { Length: > 0 };
            if (body.DesktopAlarmPcm is { Length: > 0 } pcm)
            {
                if (sound is null) db.DesktopAlarms.Add(new DesktopAlarm { AccountId = accountId, Name = body.NotificationAlarmSound, Pcm = pcm });
                else (sound.Name, sound.Pcm) = (body.NotificationAlarmSound, pcm);
            }
            else if (sound is not null) db.DesktopAlarms.Remove(sound);
        }
        var before = account.NotificationSettings?.Dnd ?? new DoNotDisturbSettings();
        account.NotificationSettings = Normalize(body) with
        {
            HasDesktopAlarm = keep,
            Dnd = before with { EndOnGameStart = body.Dnd.EndOnGameStart, FollowStatus = body.Dnd.FollowStatus },
        };
        await db.SaveChangesAsync(ct);
        return View(account.NotificationSettings);
    }

    /// <summary>
    /// Takes what a browser kept in localStorage, once: only an account with no settings of its own
    /// gets them, in one statement, so two pages offering theirs at the same moment cannot both
    /// win and a later offer never replaces what is stored. Values the server would not accept
    /// (a browser can hold anything) fall back to their defaults instead of failing the import.
    /// The original's noty column becomes every channel but the wrist and the alarm, which have
    /// their own.
    /// </summary>
    public async Task<Result<NotificationSettingsView>> ImportAsync(string accountId, NotificationSettingsImport body, CancellationToken ct)
    {
        var settings = FromBrowser(body);
        var imported = await db.Accounts.Where(a => a.UserId == accountId && a.NotificationSettings == null)
            .ExecuteUpdateAsync(set => set.SetProperty(a => a.NotificationSettings, settings), ct);
        if (imported == 0 && !await db.Accounts.AnyAsync(a => a.UserId == accountId, ct)) return AccountError.AccountNotFound;
        return await GetAsync(accountId, ct);
    }

    public async Task<Result<NotificationSettingsView>> SetDoNotDisturbAsync(string accountId, DoNotDisturbRequest request, CancellationToken ct)
    {
        var account = await db.Accounts.FirstOrDefaultAsync(a => a.UserId == accountId, ct);
        if (account is null) return AccountError.AccountNotFound;
        var settings = account.NotificationSettings ?? NotificationKinds.Defaults();
        DoNotDisturbSettings? dnd = request.Duration switch
        {
            "off" => settings.Dnd with { Indefinite = false, Until = null, GameStartedAt = null },
            "1h" => settings.Dnd with { Indefinite = false, Until = time.GetUtcNow().AddHours(1) },
            "3h" => settings.Dnd with { Indefinite = false, Until = time.GetUtcNow().AddHours(3) },
            "untilOff" => settings.Dnd with { Indefinite = true, Until = null },
            _ => null,
        };
        if (dnd is null) return NotificationSettingsError.Invalid("duration must be off, 1h, 3h or untilOff");
        // The game session it is turned on in, if one runs: "end when the game starts" means the next one.
        if (request.Duration != "off")
            dnd = dnd with { GameStartedAt = await db.GameLogClients.AsNoTracking().Where(c => c.AccountId == accountId && c.GameStartedAt != null).MaxAsync(c => c.GameStartedAt, ct) };
        account.NotificationSettings = settings with { Dnd = dnd };
        await db.SaveChangesAsync(ct);
        return View(account.NotificationSettings);
    }

    private NotificationSettingsView View(NotificationSettings? stored)
    {
        var settings = Normalize(stored ?? NotificationKinds.Defaults());
        return new NotificationSettingsView(stored is not null, settings, NotificationDecider.Explicit(settings.Dnd, time.GetUtcNow()));
    }

    /// <summary>
    /// Every channel with every kind it has: what is missing takes its default, so a kind added
    /// later needs no migration. Settings stored before the alarm column have none, and may have
    /// the Queue Ready Alarm switch it replaced: that switch on becomes group.queueReady = On in the
    /// new column, as the original's initSharedFeedFilters does, and the switch is not kept.
    /// </summary>
    public static NotificationSettings Normalize(NotificationSettings settings)
    {
        var queueReadyAlarm = settings.QueueReadyAlarm == true && settings.Channels?.ContainsKey(NotificationChannels.Alarm) != true;
        return settings with
        {
            Channels = NotificationChannels.All.ToDictionary(
                channel => channel,
                channel => NotificationKinds.For(channel).ToDictionary(
                    kind => kind.Key,
                    kind => queueReadyAlarm && channel == NotificationChannels.Alarm && kind.Key == QueueReadyKind
                        ? NotificationScopes.On
                        : settings.Channels?.GetValueOrDefault(channel)?.GetValueOrDefault(kind.Key) ?? NotificationKinds.Default(kind, channel),
                    StringComparer.Ordinal),
                StringComparer.Ordinal),
            // Settings stored before it have none, and a null column is one left out.
            FavoriteGroups = (settings.FavoriteGroups ?? []).Where(own => own.Value is not null)
                .ToDictionary(own => own.Key, own => own.Value.Distinct(StringComparer.Ordinal).ToArray(), StringComparer.Ordinal),
            DesktopAlarmPcm = null,
            DesktopVoice = settings.DesktopVoice ?? "",
            NotificationAlarmSound = settings.NotificationAlarmSound ?? "",
            QueueReadyAlarm = null,
            Wrist = settings.Wrist ?? new WristOverlaySettings(),
            Dnd = settings.Dnd ?? new DoNotDisturbSettings(),
        };
    }

    /// <summary>The one kind the Queue Ready Alarm switch sounded for.</summary>
    private const string QueueReadyKind = "group.queueReady";

    /// <summary>The longest name of an alarm sound that is kept: a file name, not a path.</summary>
    public const int MaxAlarmSoundName = 255;

    /// <summary>Why the settings cannot be saved, or null.</summary>
    public static VrcxProblem? Validate(NotificationSettings settings)
    {
        if (settings.SpeechWatches is not { Length: <= 64 } watches ||
            watches.Any(w => w is null || w.UserId is not { Length: > 4 and <= 80 } || !w.UserId.StartsWith("usr_", StringComparison.Ordinal)
                || w.Kind is not ("Online" or "Offline" or "OnPlayerJoined" or "OnPlayerLeft" or "invite" or "GPS"))
            || watches.Distinct().Count() != watches.Length)
            return NotificationSettingsError.Invalid("Expected up to 64 distinct speech watches for friends");
        if (settings.SpeechWatchCooldownSeconds is < 0 or > 3600 || settings.SpeechWatchQuietStart is < 0 or > 23
            || settings.SpeechWatchQuietEnd is < 0 or > 23 || settings.SpeechWatchTimeZone is not { Length: > 0 and <= 128 }
            || !TimeZoneInfo.TryFindSystemTimeZoneById(settings.SpeechWatchTimeZone, out _))
            return NotificationSettingsError.Invalid("Invalid speech watch schedule");
        foreach (var (channel, column) in settings.Channels ?? [])
        {
            if (!NotificationChannels.All.Contains(channel)) return NotificationSettingsError.Invalid($"'{channel}' is not a channel");
            foreach (var (key, scope) in column ?? [])
            {
                if (!NotificationKinds.ByKey.TryGetValue(key, out var kind) || (kind.WristOnly && channel != NotificationChannels.Wrist))
                    return NotificationSettingsError.Invalid($"'{key}' is not a kind of the {channel} channel");
                if (!kind.Scopes.Contains(scope))
                    return NotificationSettingsError.Invalid($"'{scope}' is not a scope of {key}; it takes {string.Join(", ", kind.Scopes)}");
            }
        }
        foreach (var (channel, groups) in settings.FavoriteGroups ?? [])
        {
            if (!NotificationChannels.All.Contains(channel)) return NotificationSettingsError.Invalid($"favoriteGroups: '{channel}' is not a channel");
            foreach (var group in groups ?? [])
                if (!FavoriteFriends.IsGroupKey(group)) return NotificationSettingsError.Invalid($"favoriteGroups: '{group}' is not a favorite friend group; expected friend:group_N or local:Name");
        }
        foreach (var (name, condition) in new[]
                 {
                     ("desktopToast", settings.DesktopToast), ("browserToast", settings.BrowserToast),
                     ("notificationTts", settings.NotificationTts), ("overlayToast", settings.OverlayToast),
                 })
            if (!NotificationKinds.Conditions.Contains(condition)) return NotificationSettingsError.Invalid($"{name} must be one of {string.Join(", ", NotificationKinds.Conditions)}");
        if (settings.NotificationTimeout is < 0 or > MaxTimeout) return NotificationSettingsError.Invalid($"notificationTimeout must be between 0 and {MaxTimeout} milliseconds");
        if (settings.NotificationOpacity is < 0 or > 100) return NotificationSettingsError.Invalid("notificationOpacity must be between 0 and 100");
        if (!Positions.Contains(settings.NotificationPosition)) return NotificationSettingsError.Invalid($"notificationPosition must be one of {string.Join(", ", Positions)}");
        if (settings.NotificationAlarmVolume is < 0 or > 100) return NotificationSettingsError.Invalid("notificationAlarmVolume must be between 0 and 100");
        if (settings.DesktopVoice is { } voice && (voice.Length > MaxDesktopVoiceLength || voice.Any(char.IsControl)))
            return NotificationSettingsError.Invalid("Invalid desktop voice name");
        if (settings.DesktopAlarmPcm is { Length: > 0 } pcm &&
            (pcm.Length > 60 * 16000 * 2 || pcm.Length % 2 != 0 || string.IsNullOrWhiteSpace(settings.NotificationAlarmSound)))
            return NotificationSettingsError.Invalid("Expected up to one minute of named 16 kHz mono PCM audio");
        if (settings.NotificationAlarmSound is { Length: > MaxAlarmSoundName }) return NotificationSettingsError.Invalid($"notificationAlarmSound must be a file name of at most {MaxAlarmSoundName} characters");
        return null;
    }

    /// <summary>
    /// A browser's stored settings as the server's. The upgrades are the original's
    /// (legacy/src/stores/settings/notifications.js, initNotificationsSettings): a missing key takes
    /// its default, a boop of On becomes Friends, and filters with no alarm column get one, with
    /// group.queueReady On when VRCX_queueReadyAlarm was.
    /// </summary>
    public static NotificationSettings FromBrowser(NotificationSettingsImport body)
    {
        var single = body.Settings ?? new NotificationSettings();
        var defaults = new NotificationSettings();
        var settings = single with
        {
            Channels = NotificationChannels.All.ToDictionary(
                channel => channel,
                channel => NotificationKinds.For(channel).ToDictionary(
                    kind => kind.Key,
                    kind =>
                    {
                        var column = channel == NotificationChannels.Wrist ? body.Wrist : channel == NotificationChannels.Alarm ? body.Alarm : body.Noty;
                        var saved = column?.GetValueOrDefault(kind.Key);
                        if (channel == NotificationChannels.Alarm && body.Alarm is null && single.QueueReadyAlarm == true && kind.Key == QueueReadyKind) saved = NotificationScopes.On;
                        if (kind.Key == "boop" && saved == NotificationScopes.On) saved = NotificationScopes.Friends;
                        return saved is not null && kind.Scopes.Contains(saved) ? saved : NotificationKinds.Default(kind, channel);
                    },
                    StringComparer.Ordinal),
                StringComparer.Ordinal),
            // A browser never had it.
            FavoriteGroups = [],
            DesktopToast = Known(single.DesktopToast, defaults.DesktopToast),
            BrowserToast = Known(single.BrowserToast, defaults.BrowserToast),
            NotificationTts = Known(single.NotificationTts, defaults.NotificationTts),
            OverlayToast = Known(single.OverlayToast, defaults.OverlayToast),
            NotificationTimeout = Math.Clamp(single.NotificationTimeout, 0, MaxTimeout),
            NotificationOpacity = Math.Clamp(single.NotificationOpacity, 0, 100),
            NotificationPosition = Positions.Contains(single.NotificationPosition) ? single.NotificationPosition : defaults.NotificationPosition,
            NotificationAlarmVolume = Math.Clamp(single.NotificationAlarmVolume, 0, 100),
            // The original's VRCX_notificationAlarmSound is a path on the PC it ran on, which no page can read.
            HasDesktopAlarm = false,
            DesktopAlarmPcm = null,
            DesktopVoice = "",
            NotificationAlarmSound = "",
            QueueReadyAlarm = null,
            Wrist = single.Wrist ?? new WristOverlaySettings(),
            // A browser never had it.
            Dnd = new DoNotDisturbSettings(),
        };
        return settings;

        static string Known(string? condition, string fallback) => condition is not null && NotificationKinds.Conditions.Contains(condition) ? condition : fallback;
    }
}
