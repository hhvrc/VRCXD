using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// Where the account is now has one answer (CurrentLocations): the sidebar's own row (GET me), the
// New Instance dialog's current location (the instance options) and the Player List give the same,
// the game log while the game runs, else VRChat's location, with VRChat's later move winning over
// a stay left open.
public sealed class CurrentLocationTests
{
    private const string First = "wrld_here:1~region(eu)";
    private const string Second = "wrld_there:2~region(eu)";

    private static async Task<VrcxScenario> StartAsync()
    {
        var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        app.Vrchat
            .Json($"users/{app.AccountId}/groups", "[]")
            .Json($"users/{app.AccountId}/groups/permissions", "{}");
        return app;
    }

    /// <summary>What the three places say, in the order: me, instance options, player list.</summary>
    private static async Task<string?[]> AnswersAsync(VrcxScenario app)
    {
        var me = await app.GetJsonAsync(app.AccountPath("me"));
        var options = await app.GetJsonAsync(app.AccountPath("instances/options"));
        var list = await app.GetJsonAsync(app.AccountPath("player-list"));
        static string? Read(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;
        return [Read(me, "currentLocation"), Read(options, "currentLocation"), Read(list, "location")];
    }

    [Test]
    public async Task With_no_pc_all_three_follow_vrchats_location()
    {
        await using var app = await StartAsync();
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { null, null, null });

        await app.Pipeline.UserLocationAsync(First);

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });
    }

    [Test]
    public async Task While_the_game_runs_all_three_follow_its_log_ahead_of_an_older_vrchat_location()
    {
        await using var app = await StartAsync();
        await app.Pipeline.UserLocationAsync(Second);
        app.Time.Advance(TimeSpan.FromMinutes(1));

        await using var pc = await app.ConnectDesktopAsync("pc-current");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(app.Time.GetUtcNow()), GameLog.Location(First, "Here").At(app.Time.GetUtcNow()));

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });
    }

    // A stay stays open when the PC goes away without saying the game stopped; VRChat saying the
    // account moved after it is where the account is, in all three places.
    [Test]
    public async Task A_later_vrchat_move_wins_over_a_stay_left_open_in_all_three()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-stale");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(app.Time.GetUtcNow()), GameLog.Location(First, "Here").At(app.Time.GetUtcNow()));
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });

        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(Second);

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { Second, Second, Second });
    }
}
