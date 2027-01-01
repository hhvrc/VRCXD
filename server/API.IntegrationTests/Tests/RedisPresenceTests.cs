using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;
using VRCX.Vrchat;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// Current presence in a real Redis, with the log in a real Postgres behind it.
public sealed class RedisPresenceTests
{
    private sealed class TimedOutQueue : IPendingPresenceQueue
    {
        public TaskCompletionSource Recovered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _sweeps;
        public Task ScheduleAsync(string userId, PendingPresence pending, CancellationToken ct) => throw new TimeoutException();
        public Task CancelAsync(string userId, CancellationToken ct) => throw new TimeoutException();
        public Task<bool> StillPendingAsync(string userId, PendingPresence pending, CancellationToken ct) => throw new NotSupportedException();
        public Task CompleteAsync(string userId, PendingPresence pending, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlySet<string>> PendingAsync(IReadOnlyCollection<string> userIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<(string UserId, PendingPresence Pending)>> TakeDueAsync(DateTimeOffset cutoff, CancellationToken ct)
        {
            if (_sweeps++ == 0) throw new TimeoutException();
            Recovered.TrySetResult();
            return Task.FromResult<IReadOnlyList<(string, PendingPresence)>>([]);
        }
    }

    [Test]
    public async Task A_redis_timeout_falls_back_and_the_next_presence_tick_still_runs()
    {
        await using var app = await VrcxScenario.StartAsync();
        var queue = new TimedOutQueue();
        var debouncer = ActivatorUtilities.CreateInstance<PresenceDebouncer>(app.Services, queue);
        await Assert.That(await debouncer.ScheduleAsync("usr_timeout", PresenceKind.Offline, null, DateTimeOffset.UtcNow, default)).IsFalse();
        await debouncer.CancelAsync("usr_timeout", default);
        using var service = ActivatorUtilities.CreateInstance<PendingPresenceService>(app.Services, debouncer);
        await service.StartAsync(default);
        await queue.Recovered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        await service.StopAsync(default);
    }

    private static async Task MoveAsync(VrcxScenario app, string userId, PresenceKind kind, string? location, DateTimeOffset at)
    {
        await using var db = app.CreateDbContext();
        var store = app.Services.GetRequiredService<VrchatStore>();
        var user = await store.EnsureUserAsync(db, userId, userId, at, CancellationToken.None);
        await store.ApplyPresenceAsync(db, user, kind, location, null, "standalonewindows", at, CancellationToken.None);
        await db.SaveChangesAsync();
    }

    [Test]
    public async Task A_second_online_report_in_private_starts_the_private_stay_even_without_a_gps_row()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string id = "usr_private_stay";
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        await MoveAsync(app, id, PresenceKind.Online, "wrld_first:1", start);
        await MoveAsync(app, id, PresenceKind.Online, "private", start.AddMinutes(10));
        await MoveAsync(app, id, PresenceKind.Online, "private", start.AddMinutes(12));
        await MoveAsync(app, id, PresenceKind.Location, "wrld_next:2", start.AddMinutes(17));

        await using var db = app.CreateDbContext();
        var move = await db.PresenceEvents.SingleAsync(e => e.UserId == id && e.Kind == PresenceKind.Location);
        await Assert.That(move.PreviousLocation).IsEqualTo("private");
        await Assert.That(move.DurationAtPrevious).IsEqualTo(TimeSpan.FromMinutes(7));
    }

    [Test]
    public async Task A_move_is_logged_in_postgres_cached_in_redis_and_leaves_the_users_row_alone()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string id = "usr_redis_move";
        const string first = "wrld_redis:1~region(eu)";
        const string second = "wrld_redis:2~region(eu)";
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-30);

        await MoveAsync(app, id, PresenceKind.Online, first, t0);
        DateTimeOffset updatedAt;
        await using (var db = app.CreateDbContext()) updatedAt = await db.Users.Where(u => u.Id == id).Select(u => u.UpdatedAt).SingleAsync();

        await MoveAsync(app, id, PresenceKind.Location, second, t0.AddMinutes(5));

        var cached = await app.Services.GetRequiredService<IPresenceCache>().GetAsync(id, CancellationToken.None);
        await Assert.That((cached.State, cached.Location, cached.CurrentInstanceLocation)).IsEqualTo((UserState.Online, second, second));

        await using (var db = app.CreateDbContext())
        {
            await Assert.That(await db.Users.Where(u => u.Id == id).Select(u => u.UpdatedAt).SingleAsync()).IsEqualTo(updatedAt);
            await Assert.That(await db.PresenceEvents.CountAsync(e => e.UserId == id)).IsEqualTo(2);

            // The pipeline visits now come out of the log.
            var visits = await db.InstanceVisits.AsNoTracking().Where(v => v.UserId == id).OrderBy(v => v.JoinedAt).ToListAsync();
            await Assert.That(visits.Select(v => (v.InstanceLocation, v.Source, v.LeftAt is null)))
                .IsEquivalentTo(new[] { (first, VisitSource.Pipeline, false), (second, VisitSource.Pipeline, true) });
        }

        var cache = app.Services.GetRequiredService<IPresenceCache>();
        await Assert.That((await cache.GetOccupantsAsync(first, CancellationToken.None)).Count).IsEqualTo(0);
        await Assert.That((await cache.GetOccupantsAsync(second, CancellationToken.None)).Single().UserId).IsEqualTo(id);

        using var client = app.CreateClient();
        var body = await client.GetFromJsonAsync<JsonElement>($"/1/users/{id}");
        await Assert.That(body.GetProperty("location").GetString()).IsEqualTo(second);
        await Assert.That(body.GetProperty("platform").GetString()).IsEqualTo("standalonewindows");
    }

    [Test]
    public async Task Returning_to_the_same_instance_resumes_one_stay_across_repeated_trips()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string id = "usr_return";
        const string home = "wrld_home:1~region(eu)";
        var start = app.Time.GetUtcNow().AddMinutes(-30);
        await MoveAsync(app, id, PresenceKind.Online, home, start);
        await MoveAsync(app, id, PresenceKind.Location, "traveling", start.AddMinutes(5));
        await MoveAsync(app, id, PresenceKind.Online, home, start.AddMinutes(7));
        await MoveAsync(app, id, PresenceKind.Location, "traveling", start.AddMinutes(8));
        await MoveAsync(app, id, PresenceKind.Location, home, start.AddMinutes(11));

        var cached = await app.Services.GetRequiredService<IPresenceCache>().GetAsync(id, CancellationToken.None);
        await Assert.That(cached.Location).IsEqualTo(home);
        await Assert.That(cached.CurrentInstanceLocation).IsEqualTo(home);
        await Assert.That(cached.StateSince).IsEqualTo(start);
        await Assert.That(cached.LocationSince).IsEqualTo(start.AddMinutes(5));
        await Assert.That(cached.TravelingSince).IsNull();
        await Assert.That(cached.LocationBeforeTraveling).IsNull();

        await MoveAsync(app, id, PresenceKind.Location, "wrld_other:2~region(eu)", start.AddMinutes(15));
        await using var db = app.CreateDbContext();
        var events = await db.PresenceEvents.Where(e => e.UserId == id).OrderBy(e => e.At).ToListAsync();
        await Assert.That(events.Count).IsEqualTo(2);
        await Assert.That(events[1].PreviousLocation).IsEqualTo(home);
        await Assert.That(events[1].DurationAtPrevious).IsEqualTo(TimeSpan.FromMinutes(10));
    }

    [Test]
    public async Task A_wiped_redis_is_rebuilt_from_the_log_and_a_move_in_progress_survives_reconciling()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string gone = "usr_redis_wiped";
        const string moving = "usr_redis_moving";
        const string location = "wrld_redis:3~region(eu)";
        // Whole seconds: Postgres keeps microseconds, so finer ticks would not come back equal.
        var now = DateTimeOffset.UtcNow;
        var t0 = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero).AddMinutes(-20);
        await MoveAsync(app, gone, PresenceKind.Online, location, t0);
        await MoveAsync(app, moving, PresenceKind.Online, location, t0);
        await MoveAsync(app, moving, PresenceKind.Location, "traveling", t0.AddMinutes(1));

        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        await redis.HashDeleteAsync("vrcx:presence", gone);
        await redis.KeyDeleteAsync("vrcx:presence:instance:" + location);
        await Assert.That((await app.Services.GetRequiredService<IPresenceCache>().GetAsync(gone, CancellationToken.None)).Location).IsNull();

        await app.Services.GetRequiredService<RedisPresenceCache>().ReconcileAsync(CancellationToken.None);

        var restored = await app.Services.GetRequiredService<IPresenceCache>().GetAsync(gone, CancellationToken.None);
        await Assert.That((restored.State, restored.Location, restored.LocationSince)).IsEqualTo((UserState.Online, location, (DateTimeOffset?)t0));
        await Assert.That((await app.Services.GetRequiredService<IPresenceCache>().GetOccupantsAsync(location, CancellationToken.None)).Select(o => o.UserId)).Contains(gone);
        await Assert.That((await app.Services.GetRequiredService<IPresenceCache>().GetAsync(moving, CancellationToken.None)).Location).IsEqualTo("traveling");

        // Arriving still logs the move from where they were before traveling.
        await MoveAsync(app, moving, PresenceKind.Location, "wrld_redis:4~region(eu)", t0.AddMinutes(2));
        await using var db = app.CreateDbContext();
        var arrival = await db.PresenceEvents.Where(e => e.UserId == moving).OrderByDescending(e => e.At).FirstAsync();
        await Assert.That(arrival.PreviousLocation).IsEqualTo(location);
    }

    [Test]
    public async Task Online_for_counts_from_coming_online_not_from_the_last_move_and_survives_a_rebuild()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string id = "usr_redis_state_since";
        // Whole seconds, so the rebuilt time comes back equal.
        var now = DateTimeOffset.UtcNow;
        var t0 = new DateTimeOffset(now.Ticks - now.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero).AddMinutes(-40);
        await MoveAsync(app, id, PresenceKind.Online, "wrld_redis:5~region(eu)", t0);
        await MoveAsync(app, id, PresenceKind.Location, "wrld_redis:6~region(eu)", t0.AddMinutes(10));

        var cached = await app.Services.GetRequiredService<IPresenceCache>().GetAsync(id, CancellationToken.None);
        await Assert.That((cached.StateSince, cached.PresenceChangedAt)).IsEqualTo(((DateTimeOffset?)t0, (DateTimeOffset?)t0.AddMinutes(10)));

        using var client = app.CreateClient();
        var body = await client.GetFromJsonAsync<JsonElement>($"/1/users/{id}");
        await Assert.That(body.GetProperty("stateSince").GetDateTimeOffset()).IsEqualTo(t0);

        await app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase().HashDeleteAsync("vrcx:presence", id);
        await app.Services.GetRequiredService<RedisPresenceCache>().ReconcileAsync(CancellationToken.None);
        await Assert.That((await app.Services.GetRequiredService<IPresenceCache>().GetAsync(id, CancellationToken.None)).StateSince).IsEqualTo((DateTimeOffset?)t0);

        // Going offline starts Offline For.
        await MoveAsync(app, id, PresenceKind.Offline, null, t0.AddMinutes(20));
        await Assert.That((await app.Services.GetRequiredService<IPresenceCache>().GetAsync(id, CancellationToken.None)).StateSince).IsEqualTo((DateTimeOffset?)t0.AddMinutes(20));
    }

    [Test]
    public async Task Pending_offline_changes_wait_in_redis_keep_their_first_start_and_can_be_cancelled()
    {
        await using var app = await VrcxScenario.StartAsync();
        var queue = app.Services.GetRequiredService<IPendingPresenceQueue>();
        var t0 = DateTimeOffset.UtcNow;
        await queue.ScheduleAsync("usr_pending_a", new PendingPresence(PresenceKind.Offline, "android", t0), CancellationToken.None);
        await queue.ScheduleAsync("usr_pending_a", new PendingPresence(PresenceKind.Active, null, t0.AddSeconds(30)), CancellationToken.None);
        await queue.ScheduleAsync("usr_pending_b", new PendingPresence(PresenceKind.Offline, null, t0), CancellationToken.None);
        await queue.CancelAsync("usr_pending_b", CancellationToken.None);

        await Assert.That((await queue.TakeDueAsync(t0.AddSeconds(-1), CancellationToken.None)).Count).IsEqualTo(0);
        var due = await queue.TakeDueAsync(t0.AddSeconds(1), CancellationToken.None);
        await Assert.That(due.Single().UserId).IsEqualTo("usr_pending_a");
        await Assert.That((due.Single().Pending.Kind, due.Single().Pending.Platform)).IsEqualTo((PresenceKind.Offline, "android"));
        await Assert.That((await queue.TakeDueAsync(t0.AddSeconds(1), CancellationToken.None)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_stranded_pending_change_is_repaired_and_a_lost_reply_does_not_lose_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        var queue = app.Services.GetRequiredService<IPendingPresenceQueue>();
        var redis = app.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        var now = DateTimeOffset.UtcNow;
        const string id = "usr_orphan";
        var first = new PendingPresence(PresenceKind.Offline, null, now);
        await redis.HashSetAsync("vrcx:presence:pending:data", id, JsonSerializer.Serialize(first));
        await queue.ScheduleAsync(id, first with { StartedAt = now.AddMinutes(1) }, default);
        await Assert.That((await queue.TakeDueAsync(now, default)).Single().Pending).IsEqualTo(first);
        await Assert.That((await queue.TakeDueAsync(now.AddSeconds(1), default)).Count).IsEqualTo(0);
        await Assert.That((await queue.TakeDueAsync(now.AddSeconds(31), default)).Single().Pending).IsEqualTo(first);
        await queue.CancelAsync(id, default);
        var next = first with { StartedAt = now.AddMinutes(2) };
        await queue.ScheduleAsync(id, next, default);
        await queue.CompleteAsync(id, first, default);
        await Assert.That(await queue.StillPendingAsync(id, first, default)).IsFalse();
        await Assert.That(await queue.StillPendingAsync(id, next, default)).IsTrue();
        await queue.CompleteAsync(id, next, default);
        await Assert.That((await queue.PendingAsync([id], default)).Count).IsEqualTo(0);
    }

    [Test]
    public async Task A_new_month_partition_takes_its_rows_out_of_the_default_one()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string id = "usr_partition";
        // Far enough ahead that no partition exists for it yet.
        var future = new DateTimeOffset(2031, 3, 15, 0, 0, 0, TimeSpan.Zero);
        await MoveAsync(app, id, PresenceKind.Online, "wrld_redis:5~region(eu)", future);

        await PresencePartitionService.EnsurePartitionsAsync(app.Services, future, CancellationToken.None);

        await using var db = app.CreateDbContext();
        await Assert.That(await db.PresenceEvents.CountAsync(e => e.UserId == id)).IsEqualTo(1);
        var partition = await db.Database.SqlQueryRaw<string>(
            "SELECT tableoid::regclass::text AS \"Value\" FROM presence_events WHERE user_id = {0}", id).SingleAsync();
        await Assert.That(partition).IsEqualTo("presence_events_y2031m03");
    }

    [Test]
    public async Task Author_names_follow_the_user_but_keep_the_stored_one_for_unknown_authors()
    {
        await using var app = await VrcxScenario.StartAsync();
        const string author = "usr_author_named";
        await using (var db = app.CreateDbContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.Users.Add(new User { Id = author, DisplayName = "New Name", FirstSeenAt = now, UpdatedAt = now });
            db.Avatars.Add(new Avatar { Id = "avtr_named", Name = "A", AuthorId = author, AuthorName = "Old Name", FirstSeenAt = now });
            db.Avatars.Add(new Avatar { Id = "avtr_unnamed", Name = "B", AuthorName = "Only Name", FirstSeenAt = now });
            await db.SaveChangesAsync();
        }

        using var client = app.CreateClient();
        var named = await client.GetFromJsonAsync<JsonElement>("/1/avatars/avtr_named");
        await Assert.That(named.GetProperty("authorName").GetString()).IsEqualTo("New Name");
        var unnamed = await client.GetFromJsonAsync<JsonElement>("/1/avatars/avtr_unnamed");
        await Assert.That(unnamed.GetProperty("authorName").GetString()).IsEqualTo("Only Name");

        await using var check = app.CreateDbContext();
        await Assert.That(await check.Avatars.Where(a => a.Id == "avtr_named").Select(a => a.AuthorName).SingleAsync()).IsEqualTo("Old Name");
    }
}
