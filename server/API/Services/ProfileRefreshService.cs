using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Services.Sessions;
using VRCX.Common.Services.Sync;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.API.Services;

/// <summary>
/// Keeps friends' bios current. VRChat only serves bios from profile/{id}, one user at a time,
/// and nothing announces a change, so the original refetches a friend's profile once a day
/// whenever it sees them update (PROFILE_REFRESH_INTERVAL in its userCoordinator.js, a week until
/// upstream 71e5dce7); a change found that way is what feeds the Bio feed. Here one friend every
/// 15 seconds is fetched through their friend's own session, never-fetched first.
/// Players in the instance the account's game is in come before friends, and sooner: the original
/// fetched everyone it saw join (getUser and getPublicProfile, upstream db7cb63b), so the Player
/// List has their rank, status and bio links; here one never-fetched player every 5 seconds, so a
/// full instance is filled in within minutes rather than the better part of an hour.
/// </summary>
public sealed class ProfileRefreshService(
    IDbContextFactory<VrcxContext> dbFactory,
    IAccountSessionManager sessions,
    IAccountSyncService sync,
    ILogger<ProfileRefreshService> logger,
    TimeProvider time) : BackgroundService
{
    public static readonly TimeSpan StaleAfter = TimeSpan.FromDays(1);
    /// <summary>The loop's tick, and how often a player in the account's instance may be fetched.</summary>
    public static readonly TimeSpan PlayerInterval = TimeSpan.FromSeconds(5);
    /// <summary>How often a friend's profile may be fetched, per account.</summary>
    public static readonly TimeSpan FriendInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan Retry = TimeSpan.FromHours(1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _failed = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastFriendAt = new(StringComparer.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PlayerInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            foreach (var accountId in sessions.ActiveAccountIds.ToArray())
            {
                try
                {
                    // At most one request per account per tick: a player when one is waiting, else a
                    // friend when the last friend was a while ago.
                    if (await RefreshPlayerAsync(accountId, stoppingToken) is not null) continue;
                    var now = time.GetUtcNow();
                    if (_lastFriendAt.TryGetValue(accountId, out var last) && now - last < FriendInterval) continue;
                    if (await RefreshFriendAsync(accountId, stoppingToken) is not null) _lastFriendAt[accountId] = now;
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Refreshing a friend's profile through {Account} failed", accountId);
                }
            }
        }
    }

    /// <summary>One tick for one account, unpaced: a never-fetched player in its instance, else the most overdue friend. Returns whose.</summary>
    public async Task<string?> RefreshOneAsync(string accountId, CancellationToken ct) =>
        await RefreshPlayerAsync(accountId, ct) ?? await RefreshFriendAsync(accountId, ct);

    private string[] Skip(DateTimeOffset now)
    {
        foreach (var (id, at) in _failed.ToArray())
            if (now - at > Retry) _failed.TryRemove(id, out _);
        return _failed.Keys.ToArray();
    }

    /// <summary>Fetches a never-fetched player in the account's instance, if there is one. Returns whose.</summary>
    public async Task<string?> RefreshPlayerAsync(string accountId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var skip = Skip(now);
        string? playerId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
            playerId = await NextPlayerAsync(db, accountId, skip, ct);
        if (playerId is null) return null;
        try
        {
            // users/{id} then profile/{id}; a user VRChat does not serve is left alone for a while.
            if (await sync.RefreshUserAsync(accountId, playerId, ct) is null) _failed[playerId] = now;
        }
        catch (VrchatUnauthorizedException)
        {
        }
        catch (VrchatApiException ex)
        {
            _failed[playerId] = now;
            logger.LogDebug(ex, "Player {User} could not be fetched", playerId);
        }
        return playerId;
    }

    /// <summary>Fetches the profile most overdue among the account's friends, if any is. Returns whose.</summary>
    public async Task<string?> RefreshFriendAsync(string accountId, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var skip = Skip(now);
        var dueBefore = now - StaleAfter;
        string? userId;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            userId = await db.Friendships.AsNoTracking()
                .CurrentOf(accountId)
                .Where(f => f.Friend.ProfileFetchedAt == null || f.Friend.ProfileFetchedAt <= dueBefore)
                .Where(f => !skip.Contains(f.FriendUserId))
                .OrderBy(f => f.Friend.ProfileFetchedAt != null)
                .ThenBy(f => f.Friend.ProfileFetchedAt).ThenBy(f => f.FriendUserId)
                .Select(f => f.FriendUserId)
                .FirstOrDefaultAsync(ct);
        }
        if (userId is null) return null;

        try
        {
            await sync.RefreshProfileAsync(accountId, userId, ct);
        }
        catch (VrchatUnauthorizedException)
        {
            // The session manager notices this on the account's own sync; nothing to mark here.
        }
        catch (VrchatApiException ex)
        {
            _failed[userId] = now;
            logger.LogDebug(ex, "Profile of {User} could not be fetched", userId);
        }
        return userId;
    }

    /// <summary>Someone the account's game log saw join its current instance whose profile was never read, earliest join first.</summary>
    private static async Task<string?> NextPlayerAsync(VrcxContext db, string accountId, string[] skip, CancellationToken ct)
    {
        // An account can be in several rooms at once. Keep one queue across its
        // running clients so a newer log cannot starve the first room.
        var locations = db.InstanceVisits
            .Where(v => v.UserId == accountId && v.LeftAt == null && v.Source == VisitSource.GameLog)
            .Select(v => v.InstanceLocation);
        return await db.InstanceVisits.AsNoTracking()
            .Where(v => locations.Contains(v.InstanceLocation) && v.LeftAt == null && v.Source == VisitSource.GameLog && v.UserId != accountId)
            .Where(v => v.User.ProfileFetchedAt == null && !skip.Contains(v.UserId))
            .OrderBy(v => v.JoinedAt).ThenBy(v => v.UserId)
            .Select(v => v.UserId)
            .FirstOrDefaultAsync(ct);
    }
}
