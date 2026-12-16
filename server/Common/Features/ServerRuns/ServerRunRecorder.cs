using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Features.ServerRuns;

/// <summary>
/// Writes the server's own uptime: one <c>server_runs</c> row at start, its heartbeat every 30 seconds and
/// <c>stopped_at</c> on a clean stop. Nothing else records when VRCXD was down, so without it a hole in the
/// stored history cannot be told from a bug (the import check reads it). A crash leaves <c>stopped_at</c> null and
/// the last heartbeat is the run's end, at most one heartbeat early. One single-row update per beat, no VRChat call.
/// </summary>
public sealed class ServerRunRecorder(IDbContextFactory<VrcxContext> dbs, TimeProvider time, ILogger<ServerRunRecorder> logger) : BackgroundService
{
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(30);

    /// <summary>Runs older than this are deleted at start; the import check never looks back further than the original's history it can compare.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromDays(400);

    private long? _runId;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            _runId = await OpenRunAsync(stoppingToken);
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            // Recording is a convenience: a database that is not there yet must not stop the server.
            logger.LogError(ex, "Could not record the server start");
            return;
        }

        using var timer = new PeriodicTimer(Heartbeat, time);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                await BeatAsync(_runId.Value, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not record the server heartbeat");
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        if (_runId is not { } id) return;
        try
        {
            await CloseRunAsync(id, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not record the server stop");
        }
    }

    /// <summary>Inserts this process's row and prunes old ones. Returns the row's id.</summary>
    public async Task<long> OpenRunAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await dbs.CreateDbContextAsync(ct);
        var run = new ServerRun
        {
            StartedAt = now,
            LastHeartbeatAt = now,
            Version = typeof(ServerRunRecorder).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            InstanceId = $"{Environment.MachineName}-{Guid.NewGuid().ToString("N")[..8]}",
        };
        db.ServerRuns.Add(run);
        await db.SaveChangesAsync(ct);
        var oldest = now - Keep;
        await db.ServerRuns.Where(x => x.StartedAt < oldest).ExecuteDeleteAsync(ct);
        return run.Id;
    }

    public async Task BeatAsync(long id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await dbs.CreateDbContextAsync(ct);
        await db.ServerRuns.Where(x => x.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastHeartbeatAt, now), ct);
    }

    public async Task CloseRunAsync(long id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        await using var db = await dbs.CreateDbContextAsync(ct);
        await db.ServerRuns.Where(x => x.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.LastHeartbeatAt, now).SetProperty(x => x.StoppedAt, now), ct);
    }
}
