using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Charts;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class MutualGraphConcurrencyTests
{
    [Test]
    public async Task A_fetch_reserves_the_account_during_setup_and_can_be_cancelled_then_restarted()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.Friend("usr_graph", "Friend");
        var account = await app.LoginAsync();
        var graph = app.Services.GetRequiredService<MutualGraphService>();
        const string path = "users/usr_graph/mutuals/friends";
        app.Vrchat.Json($"{path}?n=100&offset=0", "[]");
        app.Vrchat.ClearRequests();

        // Keep the first start inside the friends query until a second caller tries to start.
        await using (var db = app.CreateDbContext())
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE friendships IN ACCESS EXCLUSIVE MODE");
            var start = graph.StartFetchAsync(account, default);
            await Assert.That(graph.GetStatus(account).Running).IsTrue();
            await Assert.That(await graph.StartFetchAsync(account, default).WaitAsync(TimeSpan.FromSeconds(3))).IsFalse();
            await Assert.That(graph.CancelFetch(account)).IsTrue();
            await tx.RollbackAsync();
            await Assert.That(await start).IsTrue();
        }
        async Task<MutualGraphFetchStatus> WaitAsync() =>
            await VrcxScenario.EventuallyAsync(() => Task.FromResult(graph.GetStatus(account)), status => !status.Running);
        var cancelled = await WaitAsync();
        await Assert.That(cancelled.Running).IsFalse();
        await Assert.That(cancelled.LastCompletedAt).IsNull();
        app.Vrchat.AssertNotCalled("GET", path);

        var hold = app.Vrchat.Hold("GET", path);
        try
        {
            var starts = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => graph.StartFetchAsync(account, default)));
            await hold.Arrived;
            await Assert.That(starts.Count(started => started)).IsEqualTo(1);
            await Assert.That(await graph.StartFetchAsync(account, default)).IsFalse();
        }
        finally
        {
            hold.Release();
        }
        var completed = await WaitAsync();
        await Assert.That(completed.LastCompletedAt).IsNotNull();
        await Assert.That(completed.Processed).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", path)).IsEqualTo(1);
    }

    [Test]
    public async Task An_aborted_setup_releases_the_reservation()
    {
        await using var app = await VrcxScenario.StartAsync();
        var account = await app.LoginAsync();
        var graph = app.Services.GetRequiredService<MutualGraphService>();
        await Assert.That(async () => await graph.StartFetchAsync(account, new CancellationToken(true))).Throws<OperationCanceledException>();
        await Assert.That(graph.GetStatus(account).Running).IsFalse();
        await Assert.That(await graph.StartFetchAsync(account, default)).IsTrue();
        var status = await VrcxScenario.EventuallyAsync(() => Task.FromResult(graph.GetStatus(account)), s => !s.Running);
        await Assert.That(status.LastCompletedAt).IsNotNull();
    }
}
