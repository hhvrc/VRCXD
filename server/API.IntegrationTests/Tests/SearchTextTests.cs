using System.Text.Json;
using VRCX.Common.VrcxDb;
using VRCX.Testing;

namespace VRCX.API.IntegrationTests.Tests;

// The text someone types into a search box is matched as text. In a LIKE pattern an underscore
// stands for any one character and a percent sign for any run of them, so the searches escape
// both with a backslash; these pin that the escape reaches Postgres, with a second row that only
// the wildcard reading would match.
public sealed class SearchTextTests
{
    private static readonly ScenarioOptions WithMcp = new() { EnableMcp = true };

    [Test]
    public async Task A_feed_search_matches_an_underscore_a_percent_sign_and_a_backslash_as_typed()
    {
        await using var app = await VrcxScenario.StartAsync();
        var under = app.Vrchat.Friend("usr_search_under", "a_b");
        var plain = app.Vrchat.Friend("usr_search_plain", "axb");
        var percent = app.Vrchat.Friend("usr_search_percent", "50%off");
        var slash = app.Vrchat.Friend("usr_search_slash", @"back\slash");
        await app.LoginAsync();
        foreach (var friend in new[] { under, plain, percent, slash })
            await app.Pipeline.FriendOnlineAsync(friend, "wrld_search:1~region(eu)");

        async Task<string[]> NamesAsync(string search) =>
            (await app.GetJsonAsync(app.AccountPath($"feed?types=Online&search={Uri.EscapeDataString(search)}")))
            .EnumerateArray().Select(r => r.GetProperty("displayName").GetString()!).Distinct().Order().ToArray();

        await Assert.That(await NamesAsync("a_b")).IsEquivalentTo(new[] { "a_b" });
        await Assert.That(await NamesAsync("0%o")).IsEquivalentTo(new[] { "50%off" });
        await Assert.That(await NamesAsync(@"k\s")).IsEquivalentTo(new[] { @"back\slash" });
        await Assert.That(await NamesAsync("%")).IsEquivalentTo(new[] { "50%off" });
    }

    [Test]
    public async Task A_game_log_search_matches_an_underscore_as_typed()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var at = DateTimeOffset.UtcNow.AddHours(-2);
        await using (var db = app.CreateDbContext())
        {
            db.GameLogEvents.AddRange(
                new GameLogEvent { At = at, Kind = "Event", Data = "loaded save_file" },
                new GameLogEvent { At = at.AddSeconds(1), Kind = "Event", Data = "loaded save file" });
            await db.SaveChangesAsync();
        }

        var found = await app.GetJsonAsync(app.AccountPath("game-log?types=Event&search=save_file"));

        await Assert.That(found.EnumerateArray().Select(r => r.GetProperty("data").GetString()!).ToArray()).IsEquivalentTo(new[] { "loaded save_file" });
    }

    [Test]
    public async Task Finding_a_stored_user_matches_an_underscore_as_typed()
    {
        await using var app = await VrcxScenario.StartAsync(WithMcp);
        app.Vrchat.Friend("usr_search_find_under", "night_owl");
        app.Vrchat.Friend("usr_search_find_plain", "nightxowl");
        await app.LoginAsync();
        await using var mcp = await app.ConnectMcpAsync();

        var found = await McpTests.CallAsync(mcp, "find_user", new() { ["query"] = "t_o" });

        await Assert.That(JsonSerializer.Serialize(found)).Contains("usr_search_find_under").And.DoesNotContain("usr_search_find_plain");
    }
}
