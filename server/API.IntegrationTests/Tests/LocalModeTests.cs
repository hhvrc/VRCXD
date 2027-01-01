using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.LegacyImport;
using VRCX.Common.Services.Presence;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

public sealed class LocalModeTests
{
    [Test]
    public async Task A_comparison_can_read_its_snapshot_while_the_live_server_writes()
    {
        await using var app = await LegacyScenario.StartAsync(true);
        await using var target = await LegacyScenario.OpenTargetAsync(app);
        await target.BeginComparisonAsync(default);
        await target.StageAsync("stage_snapshot", [new StageColumn("user_id", NpgsqlTypes.NpgsqlDbType.Text)],
            [["usr_snapshot"]], default);
        const string count = "SELECT count(*) FROM users JOIN stage_snapshot s ON s.user_id = users.id";
        await Assert.That((await target.QueryAsync(count, r => r.GetInt32(0), default)).Single()).IsEqualTo(0);

        await using var db = app.CreateDbContext();
        db.Database.SetCommandTimeout(2);
        db.Users.Add(new VRCX.Common.VrcxDb.User { Id = "usr_snapshot", DisplayName = "Live" });
        await db.SaveChangesAsync();
        await Assert.That((await target.QueryAsync(count, r => r.GetInt32(0), default)).Single()).IsEqualTo(0);
        await target.RollbackAsync();
        await Assert.That(await target.Db.Users.AnyAsync(u => u.Id == "usr_snapshot")).IsTrue();
    }

    [Test]
    public async Task A_large_batch_keeps_each_references_name_and_first_sighting_together()
    {
        await using var app = await LegacyScenario.StartAsync(true);
        await using var target = await LegacyScenario.OpenTargetAsync(app);
        await target.BeginAsync(default);
        var start = DateTimeOffset.UnixEpoch;
        var initial = new References();
        var earlier = new References();
        for (var i = 0; i < 4000; i++)
        {
            initial.User($"usr_batch{i}", null, start.AddDays(1));
            earlier.User($"usr_batch{i}", $"Name {i}", start.AddTicks(i));
        }
        await initial.FlushAsync(target, default);
        await earlier.FlushAsync(target, default);
        await target.CommitAsync(default);
        var rows = await target.Db.Users.Where(u => u.Id.StartsWith("usr_batch")).ToListAsync();
        await Assert.That(rows.Count).IsEqualTo(4000);
        await Assert.That(rows.All(u => u.Id == $"usr_batch{u.FirstSeenAt.UtcTicks - start.UtcTicks}" &&
            u.DisplayName == $"Name {u.FirstSeenAt.UtcTicks - start.UtcTicks}")).IsTrue();
    }

    // Existing profiles only get the upgrade steps in LocalProfile.StartAsync. When
    // this changes, add the step and test the upgrade before recording the new schema.
    [Test]
    public async Task The_local_schema_matches_the_version_three_profile()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        var schema = await SchemaAsync(app);
        await Assert.That(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(schema))))
            .IsEqualTo("1064e63f7819845969bb0345798e117f534e36d9314986a935d852867e5b3135");
    }

    // A profile from before the MCP tokens gets the table the model describes, and keeps its rows.
    [Test]
    public async Task A_version_two_profile_gets_the_mcp_tokens_table()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        app.Vrchat.SetMe();
        await app.LoginAsync();
        var current = await SchemaAsync(app);
        await using (var db = app.CreateDbContext())
            await db.Database.ExecuteSqlRawAsync("DROP TABLE mcp_tokens; PRAGMA user_version=2;");

        await app.RestartAsync();

        await Assert.That(await SchemaAsync(app)).IsEqualTo(current);
        var created = await app.Api.PostAsJsonAsync(app.AccountPath("mcp-tokens"), new { name = "Voice" });
        await Assert.That(created.StatusCode).IsEqualTo(HttpStatusCode.OK);
        await using var after = app.CreateDbContext();
        await Assert.That((await after.Database.SqlQueryRaw<int>("SELECT user_version AS \"Value\" FROM pragma_user_version").ToListAsync()).Single()).IsEqualTo(3);
    }

    private static async Task<string> SchemaAsync(VrcxScenario app)
    {
        await using var db = app.CreateDbContext();
        var statements = await db.Database.SqlQueryRaw<string>("""
            SELECT sql AS "Value" FROM sqlite_master
            WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite_%' ORDER BY name
            """).ToListAsync();
        return string.Join("\n", statements).ReplaceLineEndings("\n");
    }

    [Test]
    public async Task A_local_profile_excludes_other_servers_and_accepts_legacy_uploads()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        await Assert.ThrowsAsync<IOException>(async () => await (await app.StartAnotherServerAsync()).DisposeAsync());
        using var request = new HttpRequestMessage(HttpMethod.Get, "/1/health/ready");
        request.Headers.Add("Origin", "http://localhost:8077");
        using var response = await app.Api.SendAsync(request);
        await Assert.That(response.Headers.Contains("Access-Control-Allow-Origin")).IsFalse();
        var upload = await app.Api.PostAsJsonAsync("/1/legacy-import", new { size = 1024 });
        await Assert.That(upload.IsSuccessStatusCode).IsTrue();
        await Assert.That((await app.Api.GetAsync("/1/health/ready")).StatusCode).IsEqualTo(HttpStatusCode.OK);
    }

    [Test]
    public async Task A_local_account_keeps_its_session_and_pending_presence_across_restarts()
    {
        await using var app = await VrcxScenario.StartAsync(new ScenarioOptions { Local = true });
        app.Vrchat.SetMe();
        var alice = app.Vrchat.Friend("usr_local_alice", "Alice", u => u.OnlineAt("wrld_local:1"));
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            await Assert.That(db.Database.IsSqlite()).IsTrue();
            await Assert.That(await db.Friendships.AnyAsync()).IsTrue();
        }
        await app.Pipeline.FriendOfflineAsync(alice);
        var until = app.Time.GetUtcNow().AddSeconds(-1);
        app.Services.GetRequiredService<VRCX.Vrchat.IRetryAfterStore>().Save(until);
        await app.RestartAsync();
        await Assert.That(app.Services.GetRequiredService<VRCX.Vrchat.IRetryAfterStore>().Load()).IsEqualTo(until);
        var friends = await app.GetJsonAsync(app.AccountPath("friends"));
        await Assert.That(friends.GetRawText()).Contains("usr_local_alice");
        var details = await app.GetJsonAsync(app.AccountPath("friends/details"));
        await Assert.That(details.GetRawText()).Contains("usr_local_alice");
        var queue = app.Services.GetRequiredService<IPendingPresenceQueue>();
        await Assert.That((await queue.PendingAsync(["usr_local_alice"], default)).Count).IsEqualTo(1);
        app.Time.Advance(TimeSpan.FromMinutes(4));
        await Assert.That(await app.Jobs.SweepPendingPresenceAsync()).IsEqualTo(1);
    }
}
