using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using StackExchange.Redis;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// What a host holds outside its own memory has to go when the host stops. A connection the container
// did not build itself is never closed by it: it stayed open, and through its event handlers kept every
// singleton of the stopped host alive, so a test run grew by a whole host with each test.
public sealed class HostDisposalTests
{
    [Test]
    public async Task Recurring_jobs_use_the_scenarios_own_redis_database_and_connection()
    {
        await using var first = await VrcxScenario.StartAsync();
        var jobs = first.Services.GetRequiredService<IRecurringJobManagerV2>();
        var redis = first.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
        const string key = "vrcx:hangfire:recurring-job:FriendSyncJob";
        await Assert.That(await redis.KeyExistsAsync(key)).IsTrue();

        await using (var second = await VrcxScenario.StartAsync())
        {
            var other = second.Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase();
            second.Services.GetRequiredService<IRecurringJobManagerV2>().RemoveIfExists("FriendSyncJob");
            await Assert.That(await other.KeyExistsAsync(key)).IsFalse();
            await Assert.That(await redis.KeyExistsAsync(key)).IsTrue();
        }

        jobs.RemoveIfExists("FriendSyncJob");
        await Assert.That(await redis.KeyExistsAsync(key)).IsFalse();
    }

    [Test]
    public async Task Stopping_the_host_closes_its_redis_connection()
    {
        IConnectionMultiplexer redis;
        await using (var app = await VrcxScenario.StartAsync())
        {
            redis = app.Services.GetRequiredService<IConnectionMultiplexer>();
            await Assert.That(redis.IsConnected).IsTrue();
        }

        await Assert.That(redis.IsConnected).IsFalse();
    }

    // The host opens its database through a data source of its own. One EF builds from a connection
    // string is kept for the life of the process, with its connections.
    [Test]
    public async Task Stopping_the_host_closes_its_database_connections()
    {
        NpgsqlDataSource database;
        await using (var app = await VrcxScenario.StartAsync())
        {
            database = app.Services.GetRequiredService<NpgsqlDataSource>();
            await using var db = app.CreateDbContext();
            await Assert.That(await db.Database.CanConnectAsync()).IsTrue();
            await using var own = await database.OpenConnectionAsync();
        }

        await Assert.That(async () => await database.OpenConnectionAsync()).Throws<ObjectDisposedException>();
    }

    // A test class outlives its test: the runner holds it, and with it any scenario it keeps, until
    // the run ends. A stopped scenario that still points at its host, and still holds every
    // request, log line and SQL command it recorded, keeps all of that alive for as long.
    [Test]
    public async Task A_stopped_scenario_lets_go_of_its_host_and_of_what_it_recorded()
    {
        var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await Assert.That(app.Vrchat.Requests.Count).IsGreaterThan(0);
        await Assert.That(app.Sql.Count).IsGreaterThan(0);

        await app.DisposeAsync();

        await Assert.That(app.Vrchat.Requests.Count).IsEqualTo(0);
        await Assert.That(app.Logs.All.Count).IsEqualTo(0);
        await Assert.That(app.Sql.Count).IsEqualTo(0);
        await Assert.That(app.Webhooks.Received.Count).IsEqualTo(0);
        await Assert.That(() => app.Services).Throws<ObjectDisposedException>();
        // Stopping twice is fine: a scenario that failed to start is stopped by StartAsync already.
        await app.DisposeAsync();
    }

    // IHttpClientFactory gives each handler it makes a timer for its lifetime (two minutes by
    // default), and a timer is held by the runtime until it fires: a stopped host that had sent a
    // webhook or asked VRChat's status page stayed in memory that long with all it held. Late in a
    // run, where most tests send through one, that was tens of hosts and gigabytes at once.
    [Test]
    public async Task A_stopped_host_that_made_an_http_client_can_be_collected()
    {
        // What the host's stopping left running ends within moments; the handler's timer would not
        // for two minutes.
        await Assert.That(await CollectedAsync(StartAndStopAsync)).IsTrue();
    }

    // Microsoft.Extensions.AI caches each MCP tool's reflection descriptor in a table keyed by the
    // tools' serializer options, and the descriptor holds the host's services. Keyed by the SDK's
    // static defaults, every host that registered the tools stayed for the rest of the process: the
    // MCP tests' hosts were 15 of the 17 still alive at the end of a run.
    [Test]
    public async Task A_stopped_host_that_served_an_mcp_session_can_be_collected()
    {
        await Assert.That(await CollectedAsync(StartMcpAndStopAsync)).IsTrue();
    }

    /// <summary>
    /// Whether the host <paramref name="startAndStop"/> ran is collected within ten seconds. A host
    /// is built before it and one after: the first host of the process stays for good (OpenTelemetry's
    /// self-diagnostics loop starts once and keeps the execution context it started in), and so does
    /// the last one built (Hangfire's static job activator), whatever this test is about.
    /// </summary>
    private static async Task<bool> CollectedAsync(Func<Task<WeakReference>> startAndStop)
    {
        await (await VrcxScenario.StartAsync()).DisposeAsync();
        var services = await startAndStop();
        await (await VrcxScenario.StartAsync()).DisposeAsync();
        for (var i = 0; i < 50 && services.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            if (services.IsAlive) await Task.Delay(200);
        }
        return !services.IsAlive;
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> StartAndStopAsync()
    {
        await using var app = await VrcxScenario.StartAsync();
        using var client = app.Services.GetRequiredService<IHttpClientFactory>().CreateClient(VRCX.Common.Features.Notifications.Webhooks.WebhookSender.ClientName);
        return new WeakReference(app.Services);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static async Task<WeakReference> StartMcpAndStopAsync()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { EnableMcp = true });
        var mcp = await app.ConnectMcpAsync();
        await Assert.That((await mcp.ListToolsAsync()).Count).IsGreaterThan(0);
        return new WeakReference(app.Services);
    }
}
