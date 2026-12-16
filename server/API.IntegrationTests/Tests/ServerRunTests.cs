using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using VRCX.Common.Features.ServerRuns;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The server records its own uptime so the import check can tell a hole in the history from a bug.
public sealed class ServerRunTests
{
    private static ServerRunRecorder RecorderOf(VrcxScenario app) =>
        new(app.Services.GetRequiredService<IDbContextFactory<VrcxContext>>(), app.Time, NullLogger<ServerRunRecorder>.Instance);

    private static async Task<List<ServerRun>> RunsAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        return await db.ServerRuns.AsNoTracking().OrderBy(x => x.StartedAt).ThenBy(x => x.Id).ToListAsync();
    }

    // The scenario host leaves the server's own loops off, so these call the recorder the way its loop does.
    [Test]
    public async Task A_started_run_is_open_and_has_no_heartbeat_yet()
    {
        await using var app = await VrcxScenario.StartAsync();

        var id = await RecorderOf(app).OpenRunAsync(CancellationToken.None);

        var run = (await RunsAsync(app)).Single(x => x.Id == id);
        await Assert.That(run.StoppedAt).IsNull();
        await Assert.That(run.LastHeartbeatAt).IsEqualTo(run.StartedAt);
        await Assert.That(run.InstanceId).IsNotNull();
    }

    [Test]
    public async Task A_clean_stop_closes_the_run_and_the_next_start_is_a_new_row()
    {
        await using var app = await VrcxScenario.StartAsync();
        var recorder = RecorderOf(app);
        var first = await recorder.OpenRunAsync(CancellationToken.None);
        app.Time.Advance(TimeSpan.FromMinutes(2));
        await recorder.CloseRunAsync(first, CancellationToken.None);
        app.Time.Advance(TimeSpan.FromMinutes(1));

        var second = await recorder.OpenRunAsync(CancellationToken.None);

        var runs = await RunsAsync(app);
        var closed = runs.Single(x => x.Id == first);
        var open = runs.Single(x => x.Id == second);
        await Assert.That(closed.StoppedAt).IsNotNull();
        await Assert.That(closed.LastHeartbeatAt).IsEqualTo(closed.StoppedAt!.Value);
        await Assert.That(open.StoppedAt).IsNull();
        await Assert.That((open.StartedAt - closed.StoppedAt!.Value - TimeSpan.FromMinutes(1)).Duration()).IsLessThan(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task A_heartbeat_moves_only_the_last_heartbeat()
    {
        await using var app = await VrcxScenario.StartAsync();
        var recorder = RecorderOf(app);
        var id = await recorder.OpenRunAsync(CancellationToken.None);

        app.Time.Advance(TimeSpan.FromSeconds(30));
        await recorder.BeatAsync(id, CancellationToken.None);

        await using var db = app.CreateDbContext();
        var run = await db.ServerRuns.AsNoTracking().SingleAsync(x => x.Id == id);
        // The scenario clock keeps running with the wall clock, so a step takes a little more than it was advanced.
        await Assert.That((run.LastHeartbeatAt - run.StartedAt - TimeSpan.FromSeconds(30)).Duration()).IsLessThan(TimeSpan.FromSeconds(5));
        await Assert.That(run.StoppedAt).IsNull();
    }

    [Test]
    public async Task A_run_that_was_never_stopped_keeps_no_stop_time()
    {
        await using var app = await VrcxScenario.StartAsync();
        var recorder = RecorderOf(app);
        var crashed = await recorder.OpenRunAsync(CancellationToken.None);
        app.Time.Advance(TimeSpan.FromMinutes(5));

        // The next process start does not invent an end for the one that vanished.
        await recorder.OpenRunAsync(CancellationToken.None);

        await using var db = app.CreateDbContext();
        var run = await db.ServerRuns.AsNoTracking().SingleAsync(x => x.Id == crashed);
        await Assert.That(run.StoppedAt).IsNull();
    }

    [Test]
    public async Task Runs_older_than_the_retention_are_deleted_at_start()
    {
        await using var app = await VrcxScenario.StartAsync();
        var recorder = RecorderOf(app);
        var old = await recorder.OpenRunAsync(CancellationToken.None);

        app.Time.Advance(ServerRunRecorder.Keep + TimeSpan.FromDays(1));
        var fresh = await recorder.OpenRunAsync(CancellationToken.None);

        await using var db = app.CreateDbContext();
        await Assert.That(await db.ServerRuns.AnyAsync(x => x.Id == old)).IsFalse();
        await Assert.That(await db.ServerRuns.AnyAsync(x => x.Id == fresh)).IsTrue();
    }
}
