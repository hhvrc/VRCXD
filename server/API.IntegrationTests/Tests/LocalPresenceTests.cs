using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Ingestion;
using VRCX.Common.Services.Presence;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// Local mode's presence: the pending changes and the start-up rebuild, both in the SQLite database.
public sealed class LocalPresenceTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);

    // Every command on the pending changes fails with a real SqliteException until the table is back.
    private static async Task BreakPendingAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE local_pending RENAME TO local_pending_away");
    }

    private static async Task RestorePendingAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE local_pending_away RENAME TO local_pending");
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!await condition()) await Task.Delay(50, timeout.Token);
    }

    private static PresenceEvent Event(string userId, int minutes, PresenceKind kind, string? location, string? previous, UserState? previousState) => new()
    {
        UserId = userId,
        At = T0.AddMinutes(minutes),
        Kind = kind,
        Location = location,
        PreviousLocation = previous,
        PreviousState = previousState,
        Platform = "android",
    };

    private static UserPresence Presence(UserState state, string? location, int changed, int arrived, int since) => new()
    {
        State = state,
        Location = location,
        PresenceChangedAt = T0.AddMinutes(changed),
        LocationSince = T0.AddMinutes(arrived),
        StateSince = T0.AddMinutes(since),
        Platform = "android",
    };

    private static async Task SeedAsync(VrcxScenario app, params PresenceEvent[] events)
    {
        await using var db = app.CreateDbContext();
        foreach (var id in events.Select(e => e.UserId).Distinct())
            db.Users.Add(new User { Id = id, DisplayName = id, FirstSeenAt = T0, UpdatedAt = T0 });
        await db.SaveChangesAsync();
        // One at a time, so the ids follow the order given.
        foreach (var e in events)
        {
            db.PresenceEvents.Add(e);
            await db.SaveChangesAsync();
        }
    }

    [Test]
    public async Task A_sqlite_failure_applies_changes_at_once_and_shows_nobody_as_pending()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        const string id = "usr_local_waiting";
        var queue = app.Services.GetRequiredService<IPendingPresenceQueue>();
        var debouncer = app.Services.GetRequiredService<PresenceDebouncer>();
        await Assert.That(await debouncer.ScheduleAsync(id, PresenceKind.Offline, null, T0, default)).IsTrue();
        await BreakPendingAsync(app);

        // False has the caller apply the change without the wait.
        await Assert.That(await debouncer.ScheduleAsync("usr_local_other", PresenceKind.Offline, null, T0, default)).IsFalse();
        await debouncer.CancelAsync(id, default);
        await Assert.That((await queue.PendingAsync([id], default)).Count).IsEqualTo(0);

        var warnings = app.Logs.Warnings.Where(w => w.Exception is Microsoft.Data.Sqlite.SqliteException).ToList();
        await Assert.That(warnings.Count(w => w.Source.EndsWith(nameof(PresenceDebouncer), StringComparison.Ordinal))).IsEqualTo(2);
        await Assert.That(warnings.Count(w => w.Source.EndsWith("LocalPendingQueue", StringComparison.Ordinal))).IsEqualTo(1);

        await RestorePendingAsync(app);
        await Assert.That((await queue.PendingAsync([id], default)).Count).IsEqualTo(1);
    }

    [Test]
    public async Task The_sweep_survives_a_sqlite_failure_and_applies_the_change_once_it_is_over()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        const string id = "usr_local_sweep";
        var presence = app.Services.GetRequiredService<IPresenceCache>();
        // The service's own loop reads the wall clock.
        var now = DateTimeOffset.UtcNow;
        await using (var db = app.CreateDbContext())
        {
            var store = app.Services.GetRequiredService<VrchatStore>();
            var user = await store.EnsureUserAsync(db, id, id, now, default);
            await store.ApplyPresenceAsync(db, user, PresenceKind.Online, "wrld_local:1", null, "android", now.AddMinutes(-10), default);
            await db.SaveChangesAsync();
        }
        await app.Services.GetRequiredService<IPendingPresenceQueue>()
            .ScheduleAsync(id, new PendingPresence(PresenceKind.Offline, "android", now.AddMinutes(-5)), default);
        await BreakPendingAsync(app);

        using var service = ActivatorUtilities.CreateInstance<PendingPresenceService>(app.Services);
        await service.StartAsync(default);
        // Two warnings: the loop went on after the first failure.
        await WaitForAsync(() => Task.FromResult(app.Logs.Warnings.Count(w =>
            w.Source.EndsWith(nameof(PendingPresenceService), StringComparison.Ordinal)) >= 2));
        await Assert.That(service.ExecuteTask!.IsCompleted).IsFalse();
        await Assert.That((await presence.GetAsync(id, default)).State).IsEqualTo(UserState.Online);

        await RestorePendingAsync(app);
        await WaitForAsync(async () => (await presence.GetAsync(id, default)).State == UserState.Offline);
        await service.StopAsync(default);
    }

    [Test]
    public async Task Presence_is_rebuilt_from_each_users_newest_event()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        const string moved = "usr_local_moved";
        const string left = "usr_local_left";
        const string active = "usr_local_active";
        const string same = "usr_local_same";
        await SeedAsync(app,
            Event(moved, 0, PresenceKind.Online, "wrld_a:1", null, null),
            // Imported history can arrive after newer events: the time decides, not the id.
            Event(moved, 20, PresenceKind.Online, "wrld_b:1", "wrld_b:1", UserState.Online),
            Event(moved, 10, PresenceKind.Location, "wrld_b:1", "wrld_a:1", UserState.Online),
            Event(left, 0, PresenceKind.Online, "wrld_a:1", null, UserState.Offline),
            // The same moment: the later row wins.
            Event(left, 5, PresenceKind.Location, "wrld_b:1", "wrld_a:1", UserState.Online),
            Event(left, 5, PresenceKind.Offline, null, "wrld_b:1", UserState.Online),
            Event(active, 0, PresenceKind.Offline, null, "wrld_a:1", UserState.Online),
            Event(active, 7, PresenceKind.Active, null, null, UserState.Offline),
            // Nothing in the log says when this one arrived or came online.
            Event(same, 3, PresenceKind.Online, "wrld_a:1", "wrld_a:1", UserState.Online));
        var reader = app.Services.GetRequiredService<PresenceEventReader>();

        var all = await reader.ReadAsync(null, default);

        await Assert.That(all.Keys.Order()).IsEquivalentTo(new[] { moved, left, active, same });
        await Assert.That(all[moved]).IsEqualTo(Presence(UserState.Online, "wrld_b:1", changed: 20, arrived: 10, since: 0));
        await Assert.That(all[left]).IsEqualTo(Presence(UserState.Offline, null, changed: 5, arrived: 5, since: 5));
        await Assert.That(all[active]).IsEqualTo(Presence(UserState.Active, null, changed: 7, arrived: 0, since: 7));
        await Assert.That(all[same]).IsEqualTo(Presence(UserState.Online, "wrld_a:1", changed: 3, arrived: 3, since: 3));

        var some = await reader.ReadAsync([left, "usr_local_unknown"], default);
        await Assert.That(some.Keys.Order()).IsEquivalentTo(new[] { left });
        await Assert.That((await reader.ReadAsync([], default)).Count).IsEqualTo(0);
    }

    // The log only grows, and the rebuild runs at every start: it may not visit every event.
    [Test]
    public async Task The_rebuild_looks_events_up_by_user_instead_of_scanning_the_log()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        app.Sql.Reset();
        await app.Services.GetRequiredService<PresenceEventReader>().ReadAsync(null, default);
        var sql = app.Sql.Commands.Single(c => c.Contains("presence_events", StringComparison.Ordinal));

        await using var db = app.CreateDbContext();
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "EXPLAIN QUERY PLAN " + sql;
        var plan = new List<string>();
        await using (var steps = await command.ExecuteReaderAsync())
            while (await steps.ReadAsync()) plan.Add(steps.GetString(3));

        await Assert.That(plan.Where(s => s.StartsWith("SCAN", StringComparison.Ordinal)).Single()).StartsWith("SCAN u ");
        await Assert.That(plan.Any(s => s.Contains("TEMP B-TREE", StringComparison.Ordinal))).IsFalse();
    }
}
