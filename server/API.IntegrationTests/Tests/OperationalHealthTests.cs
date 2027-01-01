using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using VRCX.Common.HealthChecks;
using VRCX.Common.Services.Live;
using VRCX.Common.Services.Sync;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class OperationalHealthTests
{
    [Test]
    public async Task A_network_outside_the_allow_list_cannot_read_operational_routes()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions
        {
            KestrelPort = 0,
            ConfigureServices = services => services.AddSingleton(new VRCX.Common.Options.MetricsOptions { AllowedNetworks = [] })
        });
        foreach (var path in new[] { "/1/health", "/1/health/live", "/1/health/ready", "/1/health/accounts", "/metrics" })
        {
            using var response = await app.Api.GetAsync(path);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
        }
    }

    [Test]
    public async Task A_different_database_history_blocks_readiness_but_not_liveness()
    {
        await using var app = await VrcxScenario.StartAsync();
        var ready = await app.GetJsonAsync("/1/health/ready");
        var build = ready.GetProperty("build");
        var checks = ready.GetProperty("entries");
        await Assert.That(checks.TryGetProperty("accounts", out _)).IsFalse();
        await Assert.That(checks.GetProperty("database").GetProperty("status").GetString()).IsEqualTo("healthy");
        await Assert.That(checks.GetProperty("redis").GetProperty("status").GetString()).IsEqualTo("healthy");
        var schema = checks.GetProperty("schema").GetProperty("data");
        await Assert.That(schema.GetProperty("matchesBuild").GetBoolean()).IsTrue();
        await Assert.That(schema.GetProperty("applied").GetProperty("count").GetInt32()).IsGreaterThan(0);
        await Assert.That(schema.GetProperty("applied").GetProperty("fingerprint").GetString())
            .IsEqualTo(build.GetProperty("schema").GetProperty("fingerprint").GetString());

        // A missing intermediate migration must be detected even with the right tip.
        await using var db = app.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("""DELETE FROM "__EFMigrationsHistory" WHERE "MigrationId" = (SELECT min("MigrationId") FROM "__EFMigrationsHistory")""");
        using var blocked = await app.Api.GetAsync("/1/health/ready");
        await Assert.That(blocked.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        var live = await app.GetJsonAsync("/1/health/live");
        await Assert.That(live.GetProperty("entries").EnumerateObject().Count()).IsEqualTo(0);
        await Assert.That(live.GetProperty("build").GetProperty("version").GetString()).IsEqualTo(DeploymentManifest.Current.Version);
    }

    [Test]
    public async Task Collection_reports_aged_sync_lost_sessions_and_logouts_separately_without_blocking_deployment()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        var now = app.Time.GetUtcNow();
        var user = db.Accounts.Single(a => a.UserId == app.AccountId);
        user.LastFriendSyncAt = null;
        await db.SaveChangesAsync();
        var missing = await app.GetJsonAsync("/1/health");
        await Assert.That(missing.GetProperty("entries").GetProperty("accounts").GetProperty("data")
            .GetProperty(app.AccountId!).GetProperty("state").GetString()).IsEqualTo("never_synced");
        user.LastFriendSyncAt = now;
        await db.SaveChangesAsync();
        using var healthy = await app.Api.GetAsync("/1/health/accounts");
        await Assert.That(healthy.StatusCode).IsEqualTo(HttpStatusCode.OK);

        foreach (var id in new[] { "usr_logged_out", "usr_lost" })
        {
            db.Users.Add(new User { Id = id, DisplayName = id });
            db.Accounts.Add(new Account { UserId = id, SessionValid = false, LoggedInAt = now,
                SessionLostAt = id == "usr_lost" ? now : null });
        }
        await db.SaveChangesAsync();
        using var lost = await app.Api.GetAsync("/1/health/accounts");
        await Assert.That(lost.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        var combined = await app.GetJsonAsync("/1/health");
        var accounts = combined.GetProperty("entries").GetProperty("accounts").GetProperty("data");
        await Assert.That(accounts.GetProperty("usr_logged_out").GetProperty("state").GetString()).IsEqualTo("inactive");
        await Assert.That(accounts.GetProperty("usr_lost").GetProperty("state").GetString()).IsEqualTo("lost");
        await Assert.That(accounts.GetProperty(app.AccountId!).GetProperty("state").GetString()).IsEqualTo("collecting");
        await Assert.That((await app.Api.GetAsync("/1/health/ready")).StatusCode).IsEqualTo(HttpStatusCode.OK);
        db.Accounts.Single(a => a.UserId == "usr_lost").SessionLostAt = null;
        await db.SaveChangesAsync();
        using var inactive = await app.Api.GetAsync("/1/health/accounts");
        await Assert.That(inactive.StatusCode).IsEqualTo(HttpStatusCode.OK);
        // A normal five-minute current-user refresh does not advance LastFriendSyncAt.
        app.Time.Advance(AccountSyncService.FriendListMaxAge + TimeSpan.FromMinutes(9));
        var waiting = await app.GetJsonAsync("/1/health/accounts");
        await Assert.That(waiting.GetProperty("entries").GetProperty("accounts").GetProperty("data")
            .GetProperty(app.AccountId!).GetProperty("state").GetString()).IsEqualTo("collecting");

        app.Time.Advance(TimeSpan.FromMinutes(2));
        using var stale = await app.Api.GetAsync("/1/health/accounts");
        await Assert.That(stale.StatusCode).IsEqualTo(HttpStatusCode.ServiceUnavailable);
        var report = JsonSerializer.Deserialize<JsonElement>(await stale.Content.ReadAsStringAsync());
        await Assert.That(report.GetProperty("entries").GetProperty("accounts").GetProperty("data")
            .GetProperty(app.AccountId!).GetProperty("state").GetString()).IsEqualTo("stale");

        var metrics = await app.Api.GetStringAsync("/metrics");
        await Assert.That(metrics).Contains("vrcxd_build_info");
        await Assert.That(metrics).Contains("vrcxd_oldest_friend_sync_age_seconds");
        await Assert.That(metrics).Contains("vrcxd_health_check_up");
        await Assert.That(metrics).Contains("vrcxd_latest_session_loss_timestamp_seconds");
        await Assert.That(metrics).Contains("state=\"stale\"");
        await Assert.That(metrics).DoesNotContain("usr_lost");
    }

    [Test]
    public async Task Shutdown_releases_an_idle_socket_while_the_client_is_still_connected()
    {
        // Exercise the actual Kestrel upgrade and receive cancellation used on the host.
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { KestrelPort = 0 });
        var bus = app.Services.GetRequiredService<ILiveEventBus>();
        var before = bus.SubscriberCount;
        await using var page = await app.ConnectLiveAsync();
        await Assert.That(await VrcxScenario.EventuallyAsync(() => bus.SubscriberCount > before)).IsTrue();
        app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await page.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        // The host can also dispose the notification router's subscription during shutdown.
        var remaining = await VrcxScenario.EventuallyAsync(() => Task.FromResult(bus.SubscriberCount),
            count => count <= before, TimeSpan.FromSeconds(5));
        await Assert.That(remaining).IsLessThanOrEqualTo(before);
    }
}
