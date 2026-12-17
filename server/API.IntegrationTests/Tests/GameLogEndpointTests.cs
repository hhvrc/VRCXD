using Microsoft.EntityFrameworkCore;
using VRCX.Testing.Desktop;
using System.Net;
using System.Text.Json;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The game log endpoints answer through Common/Features/GameLog since they left the accounts
// controller. The routes, statuses and problem types are the contract and did not change with the
// move; these pin the parts no other test asks for.
public sealed class GameLogEndpointTests
{
    [Test]
    public async Task Recent_player_joins_and_leaves_have_time_indexes_and_an_account_stay_lookup()
    {
        await using var app = await VrcxScenario.StartAsync();
        await using var db = app.CreateDbContext();
        // Both time scans need a cheap way to check GameLogScope.SeenBy for each candidate.
        // PostgreSQL can otherwise sort the whole history even with a small page limit.
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT split_part(indexdef, ' USING ', 2) AS "Value"
            FROM pg_indexes WHERE schemaname = current_schema() AND tablename = 'stored_instance_visits'
            """).ToListAsync();
        await Assert.That(indexes).Contains("btree (joined_at)");
        await Assert.That(indexes).Contains("btree (left_at) WHERE (left_at IS NOT NULL)");
        await Assert.That(indexes).Contains("btree (instance_location, user_id)");
    }

    [Test]
    public async Task Reads_of_an_unknown_account_answer_account_not_found()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        Task<HttpResponseMessage>[] requests =
        [
            app.Api.GetAsync("/1/accounts/usr_nobody/game-log"),
            app.Api.GetAsync("/1/accounts/usr_nobody/game-log/sessions"),
            app.Api.GetAsync("/1/accounts/usr_nobody/player-list"),
            app.Api.DeleteAsync("/1/accounts/usr_nobody/game-log/Location:1"),
        ];
        foreach (var request in requests)
        {
            var response = await request;
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
            var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
            await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("Account.NotFound");
        }
    }

    [Test]
    public async Task An_account_with_no_game_log_reads_empty_lists_and_hiding_a_row_twice_is_fine()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();

        await Assert.That((await app.GetJsonAsync(app.AccountPath("game-log"))).GetArrayLength()).IsEqualTo(0);
        var sessions = await app.GetJsonAsync(app.AccountPath("game-log/sessions"));
        await Assert.That(sessions.GetProperty("locations").GetArrayLength()).IsEqualTo(0);
        await Assert.That(sessions.GetProperty("hasMore").GetBoolean()).IsFalse();
        await Assert.That((await app.GetJsonAsync(app.AccountPath("player-list"))).GetProperty("players").GetArrayLength()).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("previous-instances"))).GetArrayLength()).IsEqualTo(0);
        var players = await app.GetJsonAsync(app.AccountPath("previous-instances/players?location=wrld_none:1"));
        await Assert.That(players.GetProperty("players").GetArrayLength()).IsEqualTo(0);

        for (var i = 0; i < 2; i++)
            await Assert.That((await app.Api.DeleteAsync(app.AccountPath("game-log/Location:1"))).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    // Game-log rows carry the instance and the time, not whose PC stored them. Two accounts on one
    // server that were in the same instance at different times each saw the other's rows there.
    [Test]
    public async Task What_another_accounts_pc_logged_in_the_same_instance_at_another_time_is_not_in_this_accounts_game_log()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        const string here = "wrld_scope:1~private(usr_scope_owner)~region(eu)";
        var t = DateTimeOffset.UtcNow.AddHours(-5);
        t = new DateTimeOffset(t.Ticks - t.Ticks % TimeSpan.TicksPerSecond, TimeSpan.Zero);
        await using (var mine = await app.ConnectDesktopAsync("pc-scope-mine"))
            await mine.SendLogAsync(
                GameLog.Location(here, "Scope").At(t),
                GameLog.PlayerJoined("Guest", "usr_scope_guest").At(t.AddSeconds(1)),
                GameLog.VideoPlay("https://example.test/mine").At(t.AddSeconds(2)),
                GameLog.Event("Mine happened").At(t.AddSeconds(3)),
                GameLog.PortalSpawn().At(t.AddSeconds(4)),
                GameLog.LocationDestination("wrld_scope_next:1").At(t.AddMinutes(10)));
        var later = t.AddHours(1);
        await using (var theirs = await app.ConnectDesktopAsync("pc-scope-theirs", signedInAs: "usr_scope_other_account"))
            await theirs.SendLogAsync(
                GameLog.Location(here, "Scope").At(later),
                GameLog.PlayerJoined("Stranger", "usr_scope_stranger").At(later.AddSeconds(1)),
                GameLog.VideoPlay("https://example.test/theirs").At(later.AddSeconds(2)),
                GameLog.Event("Theirs happened").At(later.AddSeconds(3)),
                GameLog.PortalSpawn().At(later.AddSeconds(4)),
                GameLog.LocationDestination("wrld_scope_next:1").At(later.AddMinutes(10)));

        var rows = (await app.GetJsonAsync(app.AccountPath("game-log?types=OnPlayerJoined,OnPlayerLeft,VideoPlay,Event,PortalSpawn"))).EnumerateArray().ToList();
        string Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
        List<JsonElement> Of(string type) => rows.Where(r => r.GetProperty("type").GetString() == type).ToList();

        await Assert.That(Of("VideoPlay").Select(r => Text(r, "videoUrl"))).IsEquivalentTo(["https://example.test/mine"]);
        await Assert.That(Of("Event").Select(r => Text(r, "data"))).IsEquivalentTo(["Mine happened"]);
        await Assert.That(Of("PortalSpawn").Select(r => r.GetProperty("createdAt").GetDateTimeOffset())).IsEquivalentTo([t.AddSeconds(4)]);
        await Assert.That(Of("OnPlayerJoined").Select(r => Text(r, "userId"))).IsEquivalentTo(["usr_scope_guest"]);
        await Assert.That(Of("OnPlayerLeft").Select(r => Text(r, "userId"))).IsEquivalentTo(["usr_scope_guest"]);

        // The instances page: who came and went and what played while the account was there.
        var sessions = await app.GetJsonAsync(app.AccountPath("game-log/sessions"));
        var events = sessions.GetProperty("events").EnumerateArray().ToList();
        await Assert.That(events.Select(e => Text(e, "userId")).Where(id => id.Length > 0).Distinct()).IsEquivalentTo(["usr_scope_guest"]);
        await Assert.That(events.Where(e => e.GetProperty("type").GetString() == "VideoPlay").Select(e => Text(e, "videoUrl"))).IsEquivalentTo(["https://example.test/mine"]);
    }
}
