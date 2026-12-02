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
}
