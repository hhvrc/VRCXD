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

    // A test class outlives its test: the runner holds it, and through an IsolatedHost its scenario,
    // until the run ends. A stopped scenario that still points at its host, and still holds every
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
}
