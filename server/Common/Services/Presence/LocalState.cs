using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Services.Presence;

/// <summary>The local host restores its live cache from the log before it opens the pipeline.</summary>
internal sealed class LocalPresenceCache : IPresenceCache
{
    private readonly ConcurrentDictionary<string, UserPresence> _presence = new();

    public Task<IReadOnlyDictionary<string, UserPresence>> GetManyAsync(IReadOnlyCollection<string> userIds, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, UserPresence>>(userIds.Where(_presence.ContainsKey).Distinct().ToDictionary(id => id, id => _presence[id]));

    public Task SetManyAsync(IReadOnlyCollection<PresenceWrite> writes, CancellationToken ct)
    {
        foreach (var write in writes) _presence[write.UserId] = write.Presence;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<InstanceOccupant>> GetOccupantsAsync(string instanceLocation, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<InstanceOccupant>>(_presence.Where(p => p.Value.CurrentInstanceLocation == instanceLocation).Select(p => new InstanceOccupant(p.Key, p.Value.LocationSince)).ToList());
}

internal sealed class LocalGameState : IGameClientState
{
    private readonly ConcurrentDictionary<string, GameClientLive> _clients = new();

    public Task<GameClientLive?> GetAsync(string clientId, CancellationToken ct) =>
        Task.FromResult(_clients.GetValueOrDefault(clientId));

    public Task SetAsync(string clientId, GameClientLive live, CancellationToken ct)
    {
        _clients[clientId] = live;
        return Task.CompletedTask;
    }
}

internal sealed class LocalPending
{
    public required string UserId { get; set; }
    public PresenceKind Kind { get; set; }
    public string? Platform { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}

// A restart during the offline grace period must not strand a friend online. The local
// host has one sweeper and one process. Keep the row until the presence write commits.
internal sealed class LocalPendingQueue(IDbContextFactory<VrcxContext> factory, ILogger<LocalPendingQueue> logger) : IPendingPresenceQueue
{
    public async Task ScheduleAsync(string userId, PendingPresence pending, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO local_pending (UserId, Kind, Platform, StartedAt)
            VALUES ({userId}, {(int)pending.Kind}, {pending.Platform}, {pending.StartedAt.UtcTicks})
            ON CONFLICT(UserId) DO NOTHING
            """, ct);
    }

    public async Task CancelAsync(string userId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await db.Set<LocalPending>().Where(p => p.UserId == userId).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlyList<(string UserId, PendingPresence Pending)>> TakeDueAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var due = await db.Set<LocalPending>().Where(p => p.StartedAt <= cutoff).ToListAsync(ct);
        return due.Select(p => (p.UserId, new PendingPresence(p.Kind, p.Platform, p.StartedAt))).ToList();
    }

    private static IQueryable<LocalPending> Matching(VrcxContext db, string userId, PendingPresence pending) =>
        db.Set<LocalPending>().Where(p => p.UserId == userId && p.StartedAt == pending.StartedAt &&
            p.Kind == pending.Kind && p.Platform == pending.Platform);

    public async Task<bool> StillPendingAsync(string userId, PendingPresence pending, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await Matching(db, userId, pending).AnyAsync(ct);
    }

    public async Task CompleteAsync(string userId, PendingPresence pending, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await Matching(db, userId, pending).ExecuteDeleteAsync(ct);
    }

    public async Task<IReadOnlySet<string>> PendingAsync(IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            return await db.Set<LocalPending>().Where(p => userIds.Contains(p.UserId)).Select(p => p.UserId).ToHashSetAsync(ct);
        }
        catch (SqliteException ex)
        {
            // As without Redis, nobody is shown as pending; the friend list still loads.
            logger.LogWarning(ex, "The local database is unavailable, nobody is shown as pending offline");
            return new HashSet<string>();
        }
    }
}

// VRChat's Retry-After applies across restarts. A file avoids waiting for a busy
// database writer on the request path.
internal sealed class LocalRetryAfterStore(Options.DatabaseOptions options, ILogger<LocalRetryAfterStore> logger) : VRCX.Vrchat.IRetryAfterStore
{
    private readonly string _path = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder(options.Conn).DataSource + ".retry";

    public DateTimeOffset? Load()
    {
        try
        {
            if (File.Exists(_path) && long.TryParse(File.ReadAllText(_path), out var ticks)
                && ticks >= 0 && ticks <= DateTimeOffset.MaxValue.Ticks)
                return new DateTimeOffset(ticks, TimeSpan.Zero);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Could not read the saved VRChat pause");
        }
        return null;
    }

    public void Save(DateTimeOffset until)
    {
        try
        {
            File.WriteAllText(_path + ".new", until.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.Move(_path + ".new", _path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(error, "Could not save the VRChat pause");
        }
    }
}
