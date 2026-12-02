using Microsoft.EntityFrameworkCore;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.Locations;

/// <summary>Where the account is, since when, and whether its game log says so.</summary>
public sealed record CurrentLocation(string Location, DateTimeOffset? Since, bool FromGameLog);

/// <summary>
/// Where the account is now: the one answer the sidebar's own row (GET me), the New Instance,
/// Launch and Invite dialogs (the instance options) and the Player List give. It is the original's
/// runUpdateCurrentUserLocationFlow: the game log's open stay while the game runs, else the
/// location VRChat reports. A stay is closed when the game stops, so an open one is the game
/// running; a VRChat move newer than the stay still wins over it, because a stay stays open when
/// the PC goes away without saying the game stopped. Nothing here needs the agent connected:
/// the stay and VRChat's location are both stored.
/// </summary>
public sealed class CurrentLocations(VrcxContext db, IPresenceCache presence)
{
    /// <summary>Null when the account is in no instance.</summary>
    public Task<CurrentLocation?> CurrentLocationAsync(string accountId, CancellationToken cancellationToken) =>
        CurrentLocationAsync(db, presence, accountId, cancellationToken);

    /// <summary>The same on the caller's own context, for a service that opens one per call.</summary>
    public static async Task<CurrentLocation?> CurrentLocationAsync(VrcxContext db, IPresenceCache presence, string accountId, CancellationToken cancellationToken)
    {
        var stay = await db.InstanceVisits.AsNoTracking()
            .Where(v => v.UserId == accountId && v.LeftAt == null && v.Source == VisitSource.GameLog)
            .OrderByDescending(v => v.JoinedAt)
            .Select(v => new { v.InstanceLocation, v.JoinedAt })
            .FirstOrDefaultAsync(cancellationToken);
        var own = (await presence.GetManyAsync([accountId], cancellationToken)).GetValueOrDefault(accountId);
        var arrived = own?.LocationSince ?? own?.PresenceChangedAt;

        // Without this the page shows a room left hours ago, when the game exited without logging the leave.
        if (stay is not null && (own?.CurrentInstanceLocation is null || own.CurrentInstanceLocation == stay.InstanceLocation || arrived is null || arrived <= stay.JoinedAt))
            return new CurrentLocation(stay.InstanceLocation, stay.JoinedAt, FromGameLog: true);
        return own?.CurrentInstanceLocation is { } location ? new CurrentLocation(location, arrived, FromGameLog: false) : null;
    }
}
