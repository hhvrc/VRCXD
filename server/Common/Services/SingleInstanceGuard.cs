using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using VRCX.Common.Options;

namespace VRCX.Common.Services;

/// <summary>
/// Keeps a second server process off the same database. VRCXD is one process by design: two would
/// each open the pipeline sockets and pace VRChat requests on their own, silently doubling the
/// load VRChat sees. The holder takes a session-level Postgres advisory lock on a connection of
/// its own and keeps it for the life of the process. Advisory locks are scoped to the database, so
/// one fixed key is a lock per database. A start that finds it taken waits (a rolling update
/// overlaps the old and the new process for a moment), then fails; a held connection that dies
/// stops the host, as the lock went with it.
/// </summary>
public sealed class SingleInstanceGuard(
    DatabaseOptions database,
    SingleInstanceOptions options,
    IHostApplicationLifetime lifetime,
    TimeProvider time,
    ILogger<SingleInstanceGuard> logger) : IAsyncDisposable
{
    // "VRCXD" as bytes.
    private const long LockKey = 0x5652435844;

    /// <summary>True once the held connection died; the process then exits non-zero.</summary>
    public bool Lost { get; private set; }

    private readonly CancellationTokenSource _stop = new();
    private NpgsqlConnection? _connection;
    private Task? _watch;

    /// <summary>Takes the lock, waiting up to the configured time for the holder to let go. Throws when it stays taken.</summary>
    public async Task AcquireAsync(CancellationToken cancellationToken)
    {
        if (!options.Enabled || _connection is not null) return;

        // No pooling: a pooled connection would be reset and reused instead of closed, and the lock must end with this one.
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(database.Conn) { Pooling = false }.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            var deadline = time.GetUtcNow() + options.Wait;
            while (!await TryLockAsync(connection, cancellationToken))
            {
                if (time.GetUtcNow() >= deadline)
                {
                    logger.LogError("Another VRCXD process holds this database. VRCXD is one process by design: stop the other one (or the second replica), then start this again");
                    throw new InvalidOperationException("Another VRCXD process is already running on this database (single-instance guard).");
                }
                logger.LogError("Another VRCXD process holds this database; waiting for it to stop");
                await Task.Delay(TimeSpan.FromSeconds(1), time, cancellationToken);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        _connection = connection;
        _watch = Task.Run(() => WatchAsync(connection));
    }

    private static async Task<bool> TryLockAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
        command.Parameters.AddWithValue("key", LockKey);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task CheckConnectionAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT 1", connection) { CommandTimeout = 10 };
        await command.ExecuteScalarAsync(ct);
    }

    private async Task WatchAsync(NpgsqlConnection connection)
    {
        try
        {
            using var timer = new PeriodicTimer(options.Check, time);
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                await CheckConnectionAsync(connection, _stop.Token);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "The connection that holds the single-instance lock is gone, so another process could start; stopping");
            Lost = true;
            lifetime.StopApplication();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_watch is not null) await _watch;
        if (_connection is not null) await _connection.DisposeAsync();
        _connection = null;
        _stop.Dispose();
    }
}
