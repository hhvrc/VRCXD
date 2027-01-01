using Microsoft.EntityFrameworkCore;
using VRCX.Common.Live;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Services.Live;

/// <summary>
/// The account settings the PC's agent acts on by itself (the app launcher, the UGC folder, the
/// cache sweep), sent as <see cref="AgentSettings"/> when the agent connects and whenever they are
/// saved. The agent keeps the last copy, so they hold while the server is away. A PC has one set of
/// them, its owner's (<see cref="GameLogSession.AccountId"/>), so they are sent again when another
/// account becomes that.
/// </summary>
public sealed class AgentSettingsPush(IDbContextFactory<VrcxContext> dbFactory, DesktopClients desktops)
{
    /// <param name="s">The settings of the PC's owner.</param>
    /// <param name="gameLogOff">Whether the PC's logs go unread, when that is not the owner's to say alone.</param>
    public static ClientAction For(AccountSettings s, bool? gameLogOff = null) => new()
    {
        ApplyAgentSettings = new AgentSettings
        {
            AppLauncherEnabled = s.EnableAppLauncher,
            AppLauncherKillOnExit = s.EnableAppLauncherAutoClose,
            AppLauncherRunOnce = s.EnableAppLauncherRunProcessOnce,
            RelaunchAfterCrash = s.RelaunchVrchatAfterCrash,
            AutoSweepCache = s.AutoSweepVrchatCache,
            UgcFolder = s.UgcFolderPath.Trim(),
            OpenVr = s.OpenVr,
            OpenVrAlways = s.OpenVrAlways,
            WristOverlay = s.OverlayWrist,
            OverlayMenuButton = s.OverlayButton,
            OverlayHand = Unsigned.Of(s.OverlayHand),
            GameLogDisabled = gameLogOff ?? s.GameLogDisabled,
        },
    };

    /// <summary>The push for a PC that just connected, when its agent takes settings and its account is known.</summary>
    public Task<ClientAction?> OnConnectAsync(GameLogSession session, CancellationToken ct) => PushAsync(session, connecting: true, null, ct);

    /// <summary>
    /// The push after the accounts playing on a connected PC changed, or its game started or stopped;
    /// null when what the agent has still holds. An owner this server has no settings for gets the
    /// defaults, so it does not go on with those of <paramref name="previousOwner"/>.
    /// </summary>
    public Task<ClientAction?> OnPlayersChangedAsync(GameLogSession session, string? previousOwner, CancellationToken ct) =>
        PushAsync(session, connecting: false, previousOwner, ct);

    private async Task<ClientAction?> PushAsync(GameLogSession session, bool connecting, string? previousOwner, CancellationToken ct)
    {
        if (session.AccountId is not { } owner || !desktops.IsCurrent(session.ClientId, session.Connection)
            || desktops.Get(session.ClientId) is not { } desktop) return null;
        var players = session.Running.Select(l => l.AccountId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (players.Count == 0) players.Add(owner);
        var ids = players.Append(owner).Distinct(StringComparer.Ordinal).ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var settings = await db.Accounts.AsNoTracking().Where(a => ids.Contains(a.UserId))
            .Select(a => new { a.UserId, a.Settings }).ToDictionaryAsync(a => a.UserId, a => a.Settings, StringComparer.Ordinal, ct);
        // The agent reads every log or none. While one of the accounts has its log on it reads them, and
        // the ingestor drops the lines of the others. As in the original, a log is not turned off while VRChat runs.
        var off = players.TrueForAll(id => settings.GetValueOrDefault(id)?.GameLogDisabled == true)
            && (desktop.GameLogDisabled || !desktop.GameRunning);
        desktops.SetGameLogDisabled(session.ClientId, off);
        if (!desktop.Can(Capability.Settings)) return null;
        if (!connecting && previousOwner == owner && off == desktop.GameLogDisabled) return null;
        var own = settings.GetValueOrDefault(owner);
        if (own is null && (connecting || previousOwner is null)) return null;
        return For(own ?? new AccountSettings(), off);
    }

    /// <summary>Sends saved settings to the account's PC, if it is connected and takes them.</summary>
    public Task SendAsync(DesktopClient? desktop, AccountSettings settings, CancellationToken ct)
    {
        if (desktop is null) return Task.CompletedTask;
        // The server's own view of the PC follows the setting whether or not the agent takes it.
        // A game that counts as running is one whose logs are read, for another account that plays there too.
        var off = settings.GameLogDisabled && !desktop.GameRunning;
        desktops.SetGameLogDisabled(desktop.ClientId, off);
        return desktop.Can(Capability.Settings) ? desktops.PostAsync(desktop.ClientId, For(settings, off), ct) : Task.CompletedTask;
    }
}
