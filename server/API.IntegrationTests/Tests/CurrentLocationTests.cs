using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Services.Live;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Tests;

// Where the account is now has one answer (CurrentLocations): the sidebar's own row (GET me), the
// New Instance dialog's current location (the instance options) and the Player List give the same,
// the game log while the game runs, else VRChat's location, with VRChat's later move winning over
// a stay left open unless a PC says the game runs.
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

    private static async Task WaitForNoAgentAsync(VrcxScenario app)
    {
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        await Assert.That(await VrcxScenario.EventuallyAsync(() => desktops.ConnectedIds.Count == 0, TimeSpan.FromSeconds(5))).IsTrue();
    }

    [Test]
    public async Task With_no_pc_all_three_follow_vrchats_location()
    {
        await using var app = await StartAsync();
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { null, null, null });

        await app.Pipeline.UserLocationAsync(First);

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });
    }

    // VRChat asked clients to stop polling the current user and to rely on the user-location event,
    // which now also fires while traveling and going offline. The events are taken, the place is
    // the destination once it arrives, and none of it reads auth/user.
    [Test, Regressions.Issue(954)]
    public async Task Issue_954_user_location_events_while_traveling_and_offline_move_the_place_without_reading_the_current_user()
    {
        await using var app = await StartAsync();
        await app.Pipeline.UserLocationAsync(First);
        var reads = app.Vrchat.CountOf("GET", "auth/user");
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });

        await app.Pipeline.UserLocationAsync("traveling", travelingTo: Second);

        await app.Pipeline.UserLocationAsync(Second);
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { Second, Second, Second });

        await app.Pipeline.UserLocationAsync("offline");
        await Assert.That(app.Vrchat.CountOf("GET", "auth/user")).IsEqualTo(reads);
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

    // The original's runUpdateCurrentUserLocationFlow: while the PC says the game runs, its log is
    // where the account is, also after VRChat reports a later move.
    [Test]
    public async Task While_the_game_runs_its_log_wins_over_a_later_vrchat_move_in_all_three()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-running");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(app.Time.GetUtcNow()), GameLog.Location(First, "Here").At(app.Time.GetUtcNow()));

        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(Second);

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });
    }

    // The PC went away while the game ran and came back without saying the game runs: the stay may
    // be one the game left open, so VRChat saying the account moved after it is where the account is.
    // (Had VRChat reported the move while no game was known to run, the Quest flow would have ended
    // the stay itself; QuestGameLogTests.)
    [Test]
    public async Task With_the_game_not_known_to_run_a_later_vrchat_move_wins_over_a_stale_stay_in_all_three()
    {
        await using var app = await StartAsync();
        var pc = await app.ConnectDesktopAsync("pc-back");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(app.Time.GetUtcNow()), GameLog.Location(First, "Here").At(app.Time.GetUtcNow()));
        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(Second);
        await pc.DisposeAsync();
        await WaitForNoAgentAsync(app);

        await using var back = await app.ConnectDesktopAsync("pc-back");

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { Second, Second, Second });
        await back.GameRunningAsync(true);
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });
    }

    // A stay stays open when the PC goes away without saying the game stopped; with no agent to say
    // the game runs, VRChat's presence is where the account is once it reports a later move.
    [Test]
    public async Task With_no_agent_connected_a_later_vrchat_move_wins_over_the_stay_it_left_open_in_all_three()
    {
        await using var app = await StartAsync();
        var pc = await app.ConnectDesktopAsync("pc-gone");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").At(app.Time.GetUtcNow()), GameLog.Location(First, "Here").At(app.Time.GetUtcNow()));
        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(Second);
        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { First, First, First });

        await pc.DisposeAsync();
        await WaitForNoAgentAsync(app);

        await Assert.That(await AnswersAsync(app)).IsEquivalentTo(new string?[] { Second, Second, Second });
    }
}
