using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VRCX.Common.Services;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The server is one process by design: a second one on the same database must not start, and a
// host that loses the lock must stop.
public sealed class SingleInstanceGuardTests
{
    private static readonly ScenarioOptions Guarded = new() { SingleInstanceGuard = true };

    [Test]
    public async Task A_second_server_on_the_same_database_does_not_start()
    {
        await using var app = await VrcxScenario.StartAsync(Guarded);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await app.StartAnotherServerAsync()).DisposeAsync());

        await Assert.That(refused!.Message).Contains("single-instance guard");
        await Assert.That(app.Logs.ToString()).Contains("holds this database");
    }

    [Test]
    public async Task A_restarted_server_takes_the_lock_again()
    {
        await using var app = await VrcxScenario.StartAsync(Guarded);

        // The redeploy path: the restart stops the host (releasing the lock) before it starts the next.
        await app.RestartAsync();

        await Assert.That(app.Services.GetRequiredService<SingleInstanceGuard>().Lost).IsFalse();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(async () => await (await app.StartAnotherServerAsync()).DisposeAsync());
        await Assert.That(refused!.Message).Contains("single-instance guard");
    }

    [Test]
    public async Task A_host_whose_lock_connection_dies_stops()
    {
        await using var app = await VrcxScenario.StartAsync(Guarded);
        var guard = app.Services.GetRequiredService<SingleInstanceGuard>();
        var stopping = app.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;

        await using (var db = app.CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync(
                "SELECT pg_terminate_backend(pid) FROM pg_locks WHERE locktype = 'advisory' AND database = (SELECT oid FROM pg_database WHERE datname = current_database())");
        }

        await Assert.That(stopping.WaitHandle.WaitOne(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(guard.Lost).IsTrue();
    }

    [Test]
    public async Task Hosts_without_the_guard_share_a_database_freely()
    {
        await using var app = await VrcxScenario.StartAsync();

        await using var another = await app.StartAnotherServerAsync();
    }
}
