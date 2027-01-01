using System.Collections.Concurrent;
using System.Net;
using Microsoft.EntityFrameworkCore;
using VRCX.Common.Features.Friends;
using VRCX.Common.Services.Sessions;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;

namespace VRCX.Common.Features.Charts;

public sealed class MutualGraphMetaEntry
{
    public required DateTimeOffset LastFetchedAt { get; init; }
    public required bool OptedOut { get; init; }
}

public sealed class MutualGraphFetchStatus
{
    public required bool Running { get; init; }
    public required bool CancelRequested { get; init; }
    public required int Processed { get; init; }
    public required int Total { get; init; }
    /// <summary>Set once a full fetch has finished since the server started (the original's hasFetched).</summary>
    public required DateTimeOffset? LastCompletedAt { get; init; }
}

public sealed class MutualGraphSnapshot
{
    /// <summary>Every current friend, with the ids of the friends they share with the account (empty when never fetched).</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<string>> Friends { get; init; }
    public required IReadOnlyDictionary<string, MutualGraphMetaEntry> Meta { get; init; }
    /// <summary>Display names for every id above, so the graph can label nodes without further lookups.</summary>
    public required IReadOnlyDictionary<string, string> Names { get; init; }
    public required bool OptedOut { get; init; }
    public required MutualGraphFetchStatus Fetch { get; init; }
}

public sealed record MutualRefreshResult(bool Success, bool OptedOut);

/// <summary>
/// The mutual-friend network the original built client side: for each friend, GET
/// users/{id}/mutuals/friends, stored as links and replaced per friend on each fetch.
/// The full fetch runs in the background (one per account at a time) under the shared
/// VRChat rate limit; the page polls the status. A friend answering 403/404 has sharing
/// turned off and keeps whatever links were stored before.
/// </summary>
public sealed class MutualGraphService(IDbContextFactory<VrcxContext> dbFactory, IAccountSessionManager sessions, ILogger<MutualGraphService> logger, TimeProvider time)
{
    private const string EmptyUserId = "usr_00000000-0000-0000-0000-000000000000";

    private sealed class Job
    {
        public CancellationTokenSource Cancel { get; } = new();
        public volatile int Processed;
        public volatile int Total;
        public volatile bool Running = true;
    }

    private readonly ConcurrentDictionary<string, Job> _jobs = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _completed = new();

    public async Task<MutualGraphSnapshot> GetSnapshotAsync(string accountId, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var friendIds = await db.Friendships.AsNoTracking().CurrentOf(accountId).Select(f => f.FriendUserId).Distinct().ToListAsync(ct);
        var links = await db.MutualFriendLinks.AsNoTracking().Where(l => l.OwnerUserId == accountId)
            .Select(l => new { l.FriendUserId, l.MutualUserId }).ToListAsync(ct);
        var meta = await db.MutualGraphMetas.AsNoTracking().Where(m => m.OwnerUserId == accountId).ToListAsync(ct);

        var friends = friendIds.ToDictionary(id => id, _ => (IReadOnlyList<string>)[]);
        foreach (var g in links.GroupBy(l => l.FriendUserId))
            friends[g.Key] = g.Select(l => l.MutualUserId).Where(id => id != EmptyUserId).Distinct().ToList();

        var ids = friends.Keys.Concat(friends.Values.SelectMany(v => v)).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var optedOut = await db.Accounts.AsNoTracking().Where(a => a.UserId == accountId).Select(a => a.SharedConnectionsOptOut).FirstOrDefaultAsync(ct);

        return new MutualGraphSnapshot
        {
            Friends = friends,
            Meta = meta.ToDictionary(m => m.FriendUserId, m => new MutualGraphMetaEntry { LastFetchedAt = m.LastFetchedAt, OptedOut = m.OptedOut }),
            Names = names,
            OptedOut = optedOut,
            Fetch = GetStatus(accountId),
        };
    }

    public MutualGraphFetchStatus GetStatus(string accountId)
    {
        _jobs.TryGetValue(accountId, out var job);
        var running = job is { Running: true };
        return new MutualGraphFetchStatus
        {
            Running = running,
            CancelRequested = running && job!.Cancel.IsCancellationRequested,
            Processed = job?.Processed ?? 0,
            Total = job?.Total ?? 0,
            LastCompletedAt = _completed.TryGetValue(accountId, out var at) ? at : null,
        };
    }

    /// <summary>Starts the full fetch for the account. Returns false when one is already running.</summary>
    public async Task<bool> StartFetchAsync(string accountId, CancellationToken ct)
    {
        // Reserve the account before loading the friends. Otherwise two tabs can both
        // start a traversal and only the last one remains reachable by Cancel.
        var job = new Job();
        if (_jobs.TryGetValue(accountId, out var previous))
        {
            if (previous.Running || !_jobs.TryUpdate(accountId, job, previous)) return false;
        }
        else if (!_jobs.TryAdd(accountId, job)) return false;

        List<string> friendIds;
        try
        {
            using var setup = CancellationTokenSource.CreateLinkedTokenSource(ct, job.Cancel.Token);
            await using var db = await dbFactory.CreateDbContextAsync(setup.Token);
            friendIds = await db.Friendships.AsNoTracking().CurrentOf(accountId).Select(f => f.FriendUserId).Distinct().ToListAsync(setup.Token);
        }
        catch (OperationCanceledException) when (job.Cancel.IsCancellationRequested)
        {
            job.Running = false;
            return true;
        }
        catch
        {
            job.Running = false;
            throw;
        }
        job.Total = friendIds.Count;
        _ = Task.Run(() => RunAsync(accountId, friendIds, job), CancellationToken.None);
        return true;
    }

    public bool CancelFetch(string accountId)
    {
        if (!_jobs.TryGetValue(accountId, out var job) || !job.Running) return false;
        job.Cancel.Cancel();
        return true;
    }

    // At the original's five mutual pages a second, this keeps about four seconds
    // of single-page answers in memory before making them visible together.
    private const int BatchSize = 20;

    private sealed record Refresh(string FriendId, DateTimeOffset At, Dictionary<string, string>? Names)
    {
        public bool OptedOut => Names is null;
    }

    private async Task RunAsync(string accountId, List<string> friendIds, Job job)
    {
        var ct = job.Cancel.Token;
        try
        {
            foreach (var batch in friendIds.Chunk(BatchSize))
            {
                var answers = new List<Refresh>(batch.Length);
                var interrupted = false;
                foreach (var friendId in batch)
                {
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        answers.Add(await FetchAsync(accountId, friendId, ct));
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or VrchatUnauthorizedException)
                    {
                        interrupted = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "Mutual friends of {Friend} could not be fetched", friendId);
                    }
                    job.Processed++;
                }
                // Cancel stops new requests. Keep the answers already received, including
                // the partial batch before a lost session or an interrupted page.
                if (answers.Count > 0) await SaveAsync(accountId, answers, CancellationToken.None);
                if (interrupted || ct.IsCancellationRequested) return;
            }
            if (!ct.IsCancellationRequested) _completed[accountId] = time.GetUtcNow();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Mutual graph fetch for {Account} failed", accountId);
        }
        finally
        {
            job.Running = false;
        }
    }

    /// <summary>Fetches one friend's mutuals and replaces their links. 403/404 marks them opted out and keeps old links.</summary>
    public async Task<MutualRefreshResult> RefreshFriendAsync(string accountId, string friendId, CancellationToken ct)
    {
        var answer = await FetchAsync(accountId, friendId, ct);
        await SaveAsync(accountId, [answer], ct);
        return new MutualRefreshResult(!answer.OptedOut, answer.OptedOut);
    }

    private async Task<Refresh> FetchAsync(string accountId, string friendId, CancellationToken ct)
    {
        var client = sessions.Require(accountId);
        var now = time.GetUtcNow();
        try
        {
            var names = new Dictionary<string, string>();
            foreach (var user in await client.GetAllMutualFriendsAsync(friendId, ct))
                if (!string.IsNullOrEmpty(user.Id) && user.Id != EmptyUserId) names.TryAdd(user.Id, user.DisplayName);
            return new Refresh(friendId, now, names);
        }
        catch (VrchatApiException ex) when (ex is not VrchatUnauthorizedException && ex.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
        {
            return new Refresh(friendId, now, null);
        }
    }

    private async Task SaveAsync(string accountId, List<Refresh> answers, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);

        var accepted = await AcceptRefreshesAsync(db, accountId, answers, ct);
        var replace = answers.Where(a => !a.OptedOut && accepted.Contains(a.FriendId)).ToList();
        var ids = replace.Select(a => a.FriendId).ToArray();
        if (ids.Length > 0)
            await db.MutualFriendLinks.Where(l => l.OwnerUserId == accountId && ids.Contains(l.FriendUserId)).ExecuteDeleteAsync(ct);

        // Send arrays so a dense graph costs the same number of commands as a sparse
        // one. Another account may have discovered the same stub in the meantime.
        var links = replace.SelectMany(a => a.Names!.Select(m => (a.FriendId, a.At, Id: m.Key, Name: m.Value))).ToArray();
        if (links.Length > 0)
            await InsertLinksAsync(db, accountId, links, ct);
        await transaction.CommitAsync(ct);
    }

    private static async Task<List<string>> AcceptRefreshesAsync(VrcxContext db, string accountId, List<Refresh> answers, CancellationToken ct)
    {
        // A single-friend refresh may have overtaken an earlier answer waiting in the
        // batch. Lock the metadata in ID order and replace links only for accepted rows.
        return db.Database.IsSqlite()
            ? await db.Database.SqlQuery<string>($"""
                INSERT INTO mutual_graph_meta (owner_user_id, friend_user_id, last_fetched_at, opted_out)
                SELECT {accountId}, value ->> '$.FriendId', value ->> '$.Ticks', value ->> '$.OptedOut'
                FROM json_each({System.Text.Json.JsonSerializer.Serialize(answers.Select(a => new { a.FriendId, Ticks = a.At.UtcTicks, a.OptedOut }))})
                WHERE true
                ON CONFLICT (owner_user_id, friend_user_id) DO UPDATE SET
                    last_fetched_at = excluded.last_fetched_at, opted_out = excluded.opted_out
                WHERE mutual_graph_meta.last_fetched_at <= excluded.last_fetched_at
                RETURNING friend_user_id AS "Value"
                """).ToListAsync(ct)
            : await db.Database.SqlQuery<string>($"""
            INSERT INTO mutual_graph_meta (owner_user_id, friend_user_id, last_fetched_at, opted_out)
            SELECT {accountId}, id, at, opted_out
            FROM unnest({answers.Select(a => a.FriendId).ToArray()}, {answers.Select(a => a.At).ToArray()},
                        {answers.Select(a => a.OptedOut).ToArray()}) AS m(id, at, opted_out)
            ORDER BY id
            ON CONFLICT (owner_user_id, friend_user_id) DO UPDATE SET
                last_fetched_at = excluded.last_fetched_at, opted_out = excluded.opted_out
            WHERE mutual_graph_meta.last_fetched_at <= excluded.last_fetched_at
            RETURNING friend_user_id AS "Value"
            """).ToListAsync(ct);
    }

    private static async Task InsertLinksAsync(VrcxContext db, string accountId,
        (string FriendId, DateTimeOffset At, string Id, string Name)[] links, CancellationToken ct)
    {
        if (db.Database.IsSqlite())
        {
            var json = System.Text.Json.JsonSerializer.Serialize(links.Select(l => new { l.Id, l.FriendId, l.Name, Ticks = l.At.UtcTicks }));
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO users (id, display_name, first_seen_at, updated_at, is_stub,
                    status, trust_level, developer_type, bio_links, tags, current_avatar_tags, badges, age_verified, allow_avatar_copying)
                SELECT value ->> '$.Id', value ->> '$.Name', value ->> '$.Ticks', value ->> '$.Ticks',
                    true, 'offline', 'Visitor', 'none', '[]', '[]', '[]', '[]', false, false
                FROM json_each({json}) WHERE true ON CONFLICT (id) DO NOTHING
                """, ct);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO mutual_friend_links (owner_user_id, friend_user_id, mutual_user_id, fetched_at)
                SELECT {accountId}, value ->> '$.FriendId', value ->> '$.Id', value ->> '$.Ticks'
                FROM json_each({json})
                """, ct);
            return;
        }
        var users = links.DistinctBy(l => l.Id).ToArray();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO users (id, display_name, first_seen_at, updated_at, is_stub,
                status, trust_level, developer_type, bio_links, tags, current_avatar_tags, badges, age_verified, allow_avatar_copying)
            SELECT id, name, at, at, true, 'offline', 'Visitor', 'none', ARRAY[]::text[], ARRAY[]::text[], ARRAY[]::text[], '[]', false, false
            FROM unnest({users.Select(u => u.Id).ToArray()}, {users.Select(u => u.Name).ToArray()},
                        {users.Select(u => u.At).ToArray()}) AS s(id, name, at)
            ORDER BY id ON CONFLICT (id) DO NOTHING
            """, ct);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO mutual_friend_links (owner_user_id, friend_user_id, mutual_user_id, fetched_at)
            SELECT {accountId}, friend, mutual, at
            FROM unnest({links.Select(l => l.FriendId).ToArray()}, {links.Select(l => l.Id).ToArray()},
                        {links.Select(l => l.At).ToArray()}) AS l(friend, mutual, at)
            """, ct);
    }
}
