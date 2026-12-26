using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.Charts;
using VRCX.Testing;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class MutualGraphConcurrencyTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Cancelling_a_partial_batch_keeps_the_newest_answer_for_each_completed_friend(bool refreshSeparately)
    {
        await using var app = await VrcxScenario.StartAsync();
        string[] ids = ["usr_first", "usr_second"];
        foreach (var id in ids) app.Vrchat.Friend(id, id);
        var account = await app.LoginAsync();
        var graph = app.Services.GetRequiredService<MutualGraphService>();
        app.Vrchat.ClearRequests();
        // The database can return either friend first. Hold the other request.
        var blocked = new TaskCompletionSource<(string Friend, FakeHold Hold)>(TaskCreationOptions.RunContinuationsAsynchronously);
        foreach (var id in ids)
        {
            app.Vrchat.On("GET", $"users/{id}/mutuals/friends?n=100&offset=0", _ =>
            {
                var other = ids.Single(x => x != id);
                blocked.TrySetResult((id, app.Vrchat.Hold("GET", $"users/{other}/mutuals/friends")));
                return FakeVrchatApi.Response(System.Net.HttpStatusCode.OK, """[{"id":"usr_shared","displayName":"Shared"}]""");
            });
        }
        await Assert.That(await graph.StartFetchAsync(account, default)).IsTrue();
        var (first, hold) = await blocked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await hold.Arrived;
            if (refreshSeparately)
            {
                app.Time.Advance(TimeSpan.FromSeconds(5));
                app.Vrchat.Json($"users/{first}/mutuals/friends?n=100&offset=0", """[{"id":"usr_new","displayName":"New"}]""");
                await graph.RefreshFriendAsync(account, first, default);
            }
            await Assert.That(graph.CancelFetch(account)).IsTrue();
            await VrcxScenario.EventuallyAsync(() => !graph.GetStatus(account).Running);
        }
        finally
        {
            hold.Release();
        }
        var snapshot = await graph.GetSnapshotAsync(account, default);
        await Assert.That(snapshot.Fetch.LastCompletedAt).IsNull();
        await Assert.That(snapshot.Fetch.Processed).IsEqualTo(1);
        await Assert.That(snapshot.Meta.Count).IsEqualTo(1);
        await Assert.That(snapshot.Friends[first].Single()).IsEqualTo(refreshSeparately ? "usr_new" : "usr_shared");
        await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(refreshSeparately ? 3 : 2);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task A_batch_keeps_prior_links_on_opt_out_but_replaces_an_empty_answer(bool local)
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = local });
        foreach (var id in new[] { "usr_private", "usr_empty" })
        {
            app.Vrchat.Friend(id, id);
            app.Vrchat.Json($"users/{id}/mutuals/friends?n=100&offset=0", """[{"id":"usr_shared","displayName":"Shared"}]""");
        }
        var owner = await app.LoginAsync();
        var graph = app.Services.GetRequiredService<MutualGraphService>();
        async Task FetchAsync()
        {
            app.Vrchat.ClearRequests();
            await Assert.That(await graph.StartFetchAsync(owner, default)).IsTrue();
            await VrcxScenario.EventuallyAsync(() => !graph.GetStatus(owner).Running);
            await Assert.That(app.Vrchat.Calls.Count).IsEqualTo(2);
        }
        await FetchAsync();
        app.Vrchat.Status("users/usr_private/mutuals/friends?n=100&offset=0", System.Net.HttpStatusCode.Forbidden, "{}");
        app.Vrchat.Json("users/usr_empty/mutuals/friends?n=100&offset=0", "[]");
        await FetchAsync();
        var snapshot = await graph.GetSnapshotAsync(owner, default);
        await Assert.That(snapshot.Meta["usr_private"].OptedOut).IsTrue();
        await Assert.That(snapshot.Friends["usr_private"].Single()).IsEqualTo("usr_shared");
        await Assert.That(snapshot.Meta["usr_empty"].OptedOut).IsFalse();
        await Assert.That(snapshot.Friends["usr_empty"].Count).IsEqualTo(0);
    }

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
