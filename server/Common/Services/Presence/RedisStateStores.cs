using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace VRCX.Common.Services.Presence;

/// <summary>
/// Current presence in Redis. Reads fall back to the log in Postgres while Redis is away, and
/// anything missed is put right when the connection returns.
/// </summary>
public sealed class RedisPresenceCache : IPresenceCache
{
    private const string PresenceKey = "vrcx:presence";
    private const string InstancePrefix = "vrcx:presence:instance:";

    private readonly IConnectionMultiplexer _redis;
    private readonly PresenceEventReader _log;
    private readonly ILogger<RedisPresenceCache> _logger;

    public RedisPresenceCache(IConnectionMultiplexer redis, PresenceEventReader log, ILogger<RedisPresenceCache> logger)
    {
        _redis = redis;
        _log = log;
        _logger = logger;
        _redis.ConnectionRestored += (_, _) => _ = ReconcileQuietlyAsync();
    }

    public async Task<IReadOnlyDictionary<string, UserPresence>> GetManyAsync(IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        if (userIds.Count == 0) return new Dictionary<string, UserPresence>();
        var ids = userIds.Distinct(StringComparer.Ordinal).ToArray();
        try
        {
            var values = await _redis.GetDatabase().HashGetAsync(PresenceKey, ids.Select(id => (RedisValue)id).ToArray());
            Dictionary<string, UserPresence> found = [with(StringComparer.Ordinal)];
            for (var i = 0; i < ids.Length; i++)
                if (values[i].HasValue) found[ids[i]] = Deserialize(values[i]);
            return found;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            _logger.LogWarning(ex, "Redis is unavailable, reading presence from the event log");
            return await _log.ReadAsync(ids, ct);
        }
    }

    public async Task SetManyAsync(IReadOnlyCollection<PresenceWrite> writes, CancellationToken ct)
    {
        if (writes.Count == 0) return;
        var transaction = _redis.GetDatabase().CreateTransaction();
        var tasks = new List<Task>();
        foreach (var write in writes)
        {
            tasks.Add(transaction.HashSetAsync(PresenceKey, write.UserId, JsonSerializer.Serialize(write.Presence)));
            if (write.PreviousInstance is { } left && left != write.Presence.CurrentInstanceLocation)
                tasks.Add(transaction.SetRemoveAsync(InstancePrefix + left, write.UserId));
            if (write.Presence.CurrentInstanceLocation is { } entered)
                tasks.Add(transaction.SetAddAsync(InstancePrefix + entered, write.UserId));
        }
        await transaction.ExecuteAsync();
        await Task.WhenAll(tasks);
    }

    public async Task<IReadOnlyList<InstanceOccupant>> GetOccupantsAsync(string instanceLocation, CancellationToken ct)
    {
        var ids = (await _redis.GetDatabase().SetMembersAsync(InstancePrefix + instanceLocation)).Select(v => v.ToString()).ToArray();
        var presence = await GetManyAsync(ids, ct);
        // A user whose stored presence has moved on is not here, whatever the set says.
        return presence.Where(p => p.Value.CurrentInstanceLocation == instanceLocation)
            .Select(p => new InstanceOccupant(p.Key, p.Value.LocationSince))
            .ToList();
    }

    /// <summary>
    /// Brings Redis in line with the log. Only entries older than the newest event are replaced,
    /// so states the log does not hold, like a move in progress, survive a restart.
    /// </summary>
    public async Task<int> ReconcileAsync(CancellationToken ct)
    {
        var logged = await _log.ReadAsync(null, ct);
        var stored = (await _redis.GetDatabase().HashGetAllAsync(PresenceKey))
            .ToDictionary(e => e.Name.ToString(), e => Deserialize(e.Value), StringComparer.Ordinal);
        var writes = new List<PresenceWrite>();
        foreach (var (userId, presence) in logged)
        {
            var current = stored.GetValueOrDefault(userId);
            if (current is not null && current.PresenceChangedAt >= presence.PresenceChangedAt) continue;
            writes.Add(new PresenceWrite(userId, presence, current?.CurrentInstanceLocation));
        }
        foreach (var chunk in writes.Chunk(500)) await SetManyAsync(chunk, ct);
        // Written outside any unit of work, so no commit hook tells the topics whose rows show presence.
        if (writes.Count > 0) Reconciled?.Invoke(writes.Select(w => w.UserId).ToList());
        return writes.Count;
    }

    /// <summary>
    /// Raised with the users whose presence <see cref="ReconcileAsync"/> replaced. The friend and
    /// current instance writers listen (wired where the cache is registered) and have their topics
    /// read those rows again.
    /// </summary>
    public event Action<IReadOnlyCollection<string>>? Reconciled;

    private async Task ReconcileQuietlyAsync()
    {
        try
        {
            var changed = await ReconcileAsync(CancellationToken.None);
            _logger.LogInformation("Redis came back, {Count} presence entries were put right from the log", changed);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not reconcile presence after Redis came back");
        }
    }

    private static UserPresence Deserialize(RedisValue value) => JsonSerializer.Deserialize<UserPresence>(value.ToString())!;
}

/// <summary>Pending offline transitions, in Redis so a restart does not forget them.</summary>
public sealed class RedisPendingPresenceQueue(IConnectionMultiplexer redis) : IPendingPresenceQueue
{
    private const string DueKey = "vrcx:presence:pending";
    private const string DataKey = "vrcx:presence:pending:data";

    // Keep the first report and its deadline together, even when a reply is lost.
    public async Task ScheduleAsync(string userId, PendingPresence pending, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await redis.GetDatabase().ScriptEvaluateAsync("""
            if redis.call('HSETNX', KEYS[1], ARGV[1], ARGV[2]) == 1 then
                redis.call('ZADD', KEYS[2], ARGV[3], ARGV[1])
            end
            return 1
            """, [DataKey, DueKey], [userId, JsonSerializer.Serialize(pending), pending.StartedAt.ToUnixTimeMilliseconds()]);
    }

    public async Task CancelAsync(string userId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        await redis.GetDatabase().ScriptEvaluateAsync("""
            redis.call('ZREM', KEYS[2], ARGV[1])
            return redis.call('HDEL', KEYS[1], ARGV[1])
            """, [DataKey, DueKey], [userId]);
    }

    // The old two-write implementation could leave a payload without a deadline. Repair only
    // when the counts differ and recheck the payload so a concurrent cancellation wins.
    private static async Task RepairAsync(IDatabase db)
    {
        foreach (var entry in await db.HashGetAllAsync(DataKey))
        {
            var pending = JsonSerializer.Deserialize<PendingPresence>(entry.Value.ToString())!;
            await db.ScriptEvaluateAsync("""
                if redis.call('HGET', KEYS[1], ARGV[1]) == ARGV[2] then
                    return redis.call('ZADD', KEYS[2], 'NX', ARGV[3], ARGV[1])
                end
                return 0
                """, [DataKey, DueKey], [entry.Name, entry.Value, pending.StartedAt.ToUnixTimeMilliseconds()]);
        }
    }

    public async Task<IReadOnlyList<(string UserId, PendingPresence Pending)>> TakeDueAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var db = redis.GetDatabase();
        var until = cutoff.ToUnixTimeMilliseconds();
        // Lease rather than delete. If the response is lost or Postgres is unavailable the
        // next sweep can retry, and a cancelled transition is never brought back.
        const string claim = """
            if redis.call('HLEN', KEYS[1]) > redis.call('ZCARD', KEYS[2]) and ARGV[3] == '0' then return {1} end
            local result = {}
            for _, id in ipairs(redis.call('ZRANGEBYSCORE', KEYS[2], '-inf', ARGV[1])) do
                local data = redis.call('HGET', KEYS[1], id)
                if data then
                    redis.call('ZADD', KEYS[2], ARGV[2], id)
                    table.insert(result, id)
                    table.insert(result, data)
                else
                    redis.call('ZREM', KEYS[2], id)
                end
            end
            return result
            """;
        async Task<RedisResult[]> ClaimAsync(int repaired) => (RedisResult[])(await db.ScriptEvaluateAsync(
            claim, [DataKey, DueKey], [until, until + 30_000, repaired]))!;
        var rows = await ClaimAsync(0);
        if (rows.Length == 1)
        {
            await RepairAsync(db);
            rows = await ClaimAsync(1);
        }
        var taken = new List<(string, PendingPresence)>();
        for (var i = 0; i < rows.Length; i += 2)
            taken.Add((rows[i].ToString(), JsonSerializer.Deserialize<PendingPresence>(rows[i + 1].ToString())!));
        return taken;
    }

    public async Task<bool> StillPendingAsync(string userId, PendingPresence pending, CancellationToken ct) =>
        await redis.GetDatabase().HashGetAsync(DataKey, userId) == JsonSerializer.Serialize(pending);

    public async Task CompleteAsync(string userId, PendingPresence pending, CancellationToken ct)
    {
        await redis.GetDatabase().ScriptEvaluateAsync("""
            if redis.call('HGET', KEYS[1], ARGV[1]) == ARGV[2] then
                redis.call('ZREM', KEYS[2], ARGV[1])
                return redis.call('HDEL', KEYS[1], ARGV[1])
            end
            return 0
            """, [DataKey, DueKey], [userId, JsonSerializer.Serialize(pending)]);
    }

    public async Task<IReadOnlySet<string>> PendingAsync(IReadOnlyCollection<string> userIds, CancellationToken ct)
    {
        var ids = userIds.Distinct(StringComparer.Ordinal).ToArray();
        if (ids.Length == 0) return new HashSet<string>();
        try
        {
            var values = await redis.GetDatabase().HashGetAsync(DataKey, ids.Select(id => (RedisValue)id).ToArray());
            return ids.Where((_, i) => values[i].HasValue).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception redisError) when (redisError is RedisException or TimeoutException)
        {
            // Without Redis nobody is shown as pending, which is what the original shows after a restart.
            return new HashSet<string>();
        }
    }
}

/// <summary>Each game-log client's current instance and heartbeat, which change on every batch.</summary>
public sealed class RedisGameClientState(IConnectionMultiplexer redis, ILogger<RedisGameClientState> logger) : IGameClientState
{
    private const string Key = "vrcx:gamelog:clients";

    public async Task<GameClientLive?> GetAsync(string clientId, CancellationToken ct)
    {
        try
        {
            var value = await redis.GetDatabase().HashGetAsync(Key, clientId);
            return value.HasValue ? JsonSerializer.Deserialize<GameClientLive>(value.ToString()) : null;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Redis is unavailable, game client {Client} has no live state", clientId);
            return null;
        }
    }

    public async Task SetAsync(string clientId, GameClientLive live, CancellationToken ct)
    {
        try
        {
            await redis.GetDatabase().HashSetAsync(Key, clientId, JsonSerializer.Serialize(live));
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Redis is unavailable, game client {Client} state was not stored", clientId);
        }
    }
}

/// <summary>
/// The end of VRChat's Retry-After pause, in Redis, so a restart (or a crash loop) does not forget it
/// and ask VRChat again at once. Redis being away only means the pause is not kept.
/// </summary>
public sealed class RedisRetryAfterStore(IConnectionMultiplexer redis, TimeProvider time, ILogger<RedisRetryAfterStore> logger) : VRCX.Vrchat.IRetryAfterStore
{
    private const string Key = "vrcx:vrchat:retry-after-until";

    public DateTimeOffset? Load()
    {
        try
        {
            var value = redis.GetDatabase().StringGet(Key);
            return value.HasValue && long.TryParse(value.ToString(), out var ms) ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Redis is unavailable, VRChat's Retry-After pause was not read");
            return null;
        }
    }

    public void Save(DateTimeOffset until)
    {
        try
        {
            // Gone with the pause: a key that outlives it would only ever be stale.
            redis.GetDatabase().StringSet(Key, until.ToUnixTimeMilliseconds().ToString(), until - time.GetUtcNow(), flags: CommandFlags.FireAndForget);
        }
        catch (Exception ex) when (ex is RedisException or TimeoutException)
        {
            logger.LogWarning(ex, "Redis is unavailable, VRChat's Retry-After pause was not kept");
        }
    }
}
