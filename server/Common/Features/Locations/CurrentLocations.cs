using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Locations;

/// <summary>
/// Where the account is, since when, whether its game log says so, and whether that is a game a
/// connected PC of the account reports running (<paramref name="PcGame"/>: the game's own instance, as
/// the desktop app's game log has it, not a stay VRChat's location started).
/// </summary>
public sealed record CurrentLocation(string Location, DateTimeOffset? Since, bool FromGameLog, bool PcGame = false);

/// <summary>
/// Where the account is now: the one answer the sidebar's own row (GET me), the New Instance,
/// Launch and Invite dialogs (the instance options) and the Player List give. It is the original's
/// runUpdateCurrentUserLocationFlow: the game log's open stay while the game runs, else the
/// location VRChat reports. While a connected PC of the account reports the game running, its
/// stay wins whatever VRChat says, as the original trusts its own game log. When no PC says so (none
/// connected, or the game not running), a VRChat move newer than the stay wins over it, because a
/// stay stays open when the PC goes away without saying the game stopped. Nothing here needs the
/// agent connected: the stay and VRChat's location are both stored.
/// </summary>
public sealed class CurrentLocations(VrcxContext db, IPresenceCache presence, DesktopClients desktops)
{
    /// <summary>Null when the account is in no instance.</summary>
    public Task<CurrentLocation?> CurrentLocationAsync(string accountId, CancellationToken cancellationToken) =>
        CurrentLocationAsync(db, presence, desktops, accountId, cancellationToken);

    /// <summary>The same on the caller's own context, for a service that opens one per call.</summary>
    public static async Task<CurrentLocation?> CurrentLocationAsync(VrcxContext db, IPresenceCache presence, DesktopClients desktops, string accountId, CancellationToken cancellationToken)
    {
        // Whether the game runs is asked in the same query as the stay, so this is still one round trip.
        var running = desktops.GameRunningIds;
        // A second client on a PC that is another account's.
        var playing = desktops.IsPlaying(accountId);
        var stay = await db.InstanceVisits.AsNoTracking()
            .Where(v => v.UserId == accountId && v.LeftAt == null && v.Source == VisitSource.GameLog)
            .OrderByDescending(v => v.JoinedAt)
            .Select(v => new { v.InstanceLocation, v.JoinedAt, GameRunning = playing || db.GameLogClients.Any(c => c.AccountId == accountId && running.Contains(c.ClientId)) })
            .FirstOrDefaultAsync(cancellationToken);
        var own = (await presence.GetManyAsync([accountId], cancellationToken)).GetValueOrDefault(accountId);
        var arrived = own?.LocationSince ?? own?.PresenceChangedAt;

        // Unless the game is known to run, a later VRChat move wins: without this the page shows a room
        // left hours ago, when the game exited without logging the leave.
        if (stay is not null && (stay.GameRunning || own?.CurrentInstanceLocation is null || own.CurrentInstanceLocation == stay.InstanceLocation || arrived is null || arrived <= stay.JoinedAt))
            return new CurrentLocation(stay.InstanceLocation, stay.JoinedAt, FromGameLog: true, PcGame: stay.GameRunning);
        return own?.CurrentInstanceLocation is { } location ? new CurrentLocation(location, arrived, FromGameLog: false) : null;
    }
}
