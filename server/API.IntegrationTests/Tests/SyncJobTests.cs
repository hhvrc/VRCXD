using System.Net;
using Microsoft.Extensions.DependencyInjection;
using VRCX.API.Jobs;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The two recurring syncs share one loop over the live accounts (LiveAccountSync): each live
// account is synced, a 401 ends that account's session, and any other failure is logged and the
// loop goes on.
public sealed class SyncJobTests
{
    private const string Unauthorized = """{"error":{"message":"Missing Credentials","status_code":401}}""";

    [Test]
    public async Task The_friend_sync_job_syncs_each_live_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var before = app.Vrchat.CountOf("GET", "auth/user");

        var synced = await ActivatorUtilities.CreateInstance<FriendSyncJob>(app.Services).Execute();

        await Assert.That(synced).IsEqualTo(1);
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsGreaterThan(before);
        await Assert.That(app.Logs.Errors).IsEmpty();
    }

    [Test]
    public async Task The_full_sync_job_syncs_each_live_account()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        var synced = await ActivatorUtilities.CreateInstance<FullSyncJob>(app.Services).Execute();

        await Assert.That(synced).IsEqualTo(1);
        await Assert.That(app.Logs.Errors).IsEmpty();
    }

    [Test]
    public async Task A_failed_sync_is_logged_and_keeps_the_session()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Status("auth/user", HttpStatusCode.InternalServerError, """{"error":{"message":"try again","status_code":500}}""");

        var synced = await ActivatorUtilities.CreateInstance<FriendSyncJob>(app.Services).Execute();

        await Assert.That(synced).IsEqualTo(0);
        await Assert.That(app.Logs.Errors.Any(l => l.Message.StartsWith("Friend sync failed for", StringComparison.Ordinal))).IsTrue();
        await using var db = app.CreateDbContext();
        await Assert.That(db.Accounts.Single(a => a.UserId == app.AccountId).SessionValid).IsTrue();
    }

    [Test]
    public async Task A_401_during_the_sync_ends_the_session()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat.Status("auth/user", HttpStatusCode.Unauthorized, Unauthorized);

        var synced = await ActivatorUtilities.CreateInstance<FullSyncJob>(app.Services).Execute();

        await Assert.That(synced).IsEqualTo(0);
        await using var db = app.CreateDbContext();
        await Assert.That(db.Accounts.Single(a => a.UserId == app.AccountId).SessionValid).IsFalse();
    }
}
