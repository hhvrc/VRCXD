using Microsoft.Extensions.DependencyInjection;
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
}
