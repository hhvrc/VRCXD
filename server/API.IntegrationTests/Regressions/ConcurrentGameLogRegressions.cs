using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Live;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Regressions;

/// <summary>
/// Upstream #1989: two VRChat clients on one PC. Each writes a log of its own, and what one log
/// says never changes what the other's client is doing.
/// </summary>
[Category("Regression")]
public sealed class ConcurrentGameLogRegressions
{
    private const string First = "wrld_first:1~region(eu)";
    private const string Second = "wrld_second:2~region(eu)";
    private const string Third = "wrld_third:3~region(eu)";
    private const string LogA = "output_log_2026-01-01_10-00-00.txt";
    private const string LogB = "output_log_2026-01-01_10-05-00.txt";
    private const string Other = "usr_second_account";

    /// <summary>A whole second ten minutes ago, as the log's times are.</summary>
    private static DateTimeOffset Start => DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddMinutes(-10).ToUnixTimeSeconds());

    private static LogEntry A(LogEntry entry, DateTimeOffset at) => entry.At(at).InFile(LogA);
    private static LogEntry B(LogEntry entry, DateTimeOffset at) => entry.At(at).InFile(LogB);

    /// <summary>Client A is in <paramref name="first"/> as the account, client B in <paramref name="second"/> as <paramref name="secondAccount"/>.</summary>
    private static LogEntry[] BothIn(VrcxScenario app, DateTimeOffset at, string first, string second, string secondAccount) =>
    [
        A(GameLog.UserAuthenticated(app.AccountId!, "Me"), at),
        A(GameLog.Location(first, "First"), at.AddSeconds(1)),
        B(GameLog.UserAuthenticated(secondAccount, secondAccount == app.AccountId ? "Me" : "Second"), at.AddSeconds(2)),
        B(GameLog.Location(second, "Second"), at.AddSeconds(3)),
    ];

    private static async Task<string[]> OpenAsync(VrcxScenario app, string userId)
    {
        await using var db = app.CreateDbContext();
        return await db.InstanceVisits.Where(v => v.UserId == userId && v.Source == VisitSource.GameLog && v.LeftAt == null)
            .OrderBy(v => v.InstanceLocation).Select(v => v.InstanceLocation).ToArrayAsync();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_one_account_in_two_worlds_keeps_both_stays_until_each_client_leaves()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1989-same");
        await pc.GameRunningAsync(true);
        var at = Start;

        await pc.SendLogAsync(
        [
            .. BothIn(app, at, First, Second, app.AccountId!),
            A(GameLog.PlayerJoined("Ann", "usr_ann"), at.AddSeconds(4)),
            B(GameLog.PlayerJoined("Bob", "usr_bob"), at.AddSeconds(5)),
            A(GameLog.Event("in the first"), at.AddSeconds(6)),
            B(GameLog.Event("in the second"), at.AddSeconds(6)),
        ]);

        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First, Second]);
        await using (var db = app.CreateDbContext())
        {
            await Assert.That(await OpenAsync(app, "usr_ann")).IsEquivalentTo([First]);
            await Assert.That(await OpenAsync(app, "usr_bob")).IsEquivalentTo([Second]);
            await Assert.That((await db.GameLogEvents.SingleAsync(e => e.Data == "in the first")).InstanceLocation).IsEqualTo(First);
            await Assert.That((await db.GameLogEvents.SingleAsync(e => e.Data == "in the second")).InstanceLocation).IsEqualTo(Second);
        }

        // One client moves on: only its own instance empties.
        await pc.SendLogAsync(A(GameLog.LocationDestination(Third), at.AddSeconds(10)), A(GameLog.Location(Third, "Third"), at.AddSeconds(12)));
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([Second, Third]);
        await Assert.That(await OpenAsync(app, "usr_ann")).IsEmpty();
        await Assert.That(await OpenAsync(app, "usr_bob")).IsEquivalentTo([Second]);

        // The other one quits.
        await pc.SendLogAsync(B(GameLog.Quit(), at.AddSeconds(20)));
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([Third]);
        await Assert.That(await OpenAsync(app, "usr_bob")).IsEmpty();

        // VRChat is gone altogether. A line of now first: a log still catching up is given time to be read.
        await pc.SendLogAsync(A(GameLog.Event("the last line"), DateTimeOffset.UtcNow));
        await pc.GameRunningAsync(false);
        await VrcxScenario.EventuallyAsync(async () => (await OpenAsync(app, app.AccountId!)).Length == 0);
        await using var closed = app.CreateDbContext();
        await Assert.That(await closed.InstanceVisits.CountAsync(v => v.UserId == app.AccountId && v.Source == VisitSource.GameLog)).IsEqualTo(3);
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_second_account_does_not_take_over_the_pc_or_the_first_ones_stay()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = Other, DisplayName = "Second" });
            db.Accounts.Add(new Account { UserId = Other, LoggedInAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-1989-two");
        await pc.GameRunningAsync(true);
        var at = Start;

        await pc.SendLogAsync(BothIn(app, at, First, Second, Other));

        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First]);
        await Assert.That(await OpenAsync(app, Other)).IsEquivalentTo([Second]);
        await using (var db = app.CreateDbContext())
            await Assert.That((await db.GameLogClients.SingleAsync(c => c.ClientId == "pc-1989-two")).AccountId).IsEqualTo(app.AccountId);
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        await Assert.That(desktops.AcceptsSecondaryToasts("pc-1989-two", Other)).IsFalse();
        await Assert.That((desktops.IsPlaying(app.AccountId!), desktops.IsPlaying(Other))).IsEqualTo((true, true));
        await Assert.That((desktops.PlayingLocation(app.AccountId!), desktops.PlayingLocation(Other))).IsEqualTo((First, Second));

        // The first account's client quits: the PC is the second's now, and its stay goes on.
        await pc.SendLogAsync(A(GameLog.Quit(), at.AddSeconds(10)));
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEmpty();
        await Assert.That(await OpenAsync(app, Other)).IsEquivalentTo([Second]);
        await using (var db = app.CreateDbContext())
            await Assert.That((await db.GameLogClients.SingleAsync(c => c.ClientId == "pc-1989-two")).AccountId).IsEqualTo(Other);
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_the_preferred_running_account_gets_the_shared_outputs_until_it_quits()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = Other, DisplayName = "Second" });
            db.Accounts.Add(new Account { UserId = Other, LoggedInAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        const string client = "pc-preference";
        async Task<string?> Owner()
        {
            await using var db = app.CreateDbContext();
            return (await db.GameLogClients.SingleAsync(c => c.ClientId == client)).AccountId;
        }
        var at = Start;
        await using var pc = await app.ConnectDesktopAsync(client, preferredGameAccount: Other, secondaryGameToasts: true);
        await pc.GameRunningAsync(true);
        var entries = BothIn(app, at, First, Second, Other);
        await pc.SendLogAsync(entries[..2]);
        await Assert.That(await Owner()).IsEqualTo(app.AccountId);
        await pc.SendLogAsync(entries[2..]);
        await Assert.That(await Owner()).IsEqualTo(Other);
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        await Assert.That(desktops.AcceptsSecondaryToasts(client, app.AccountId!)).IsTrue();
        await Assert.That(desktops.AcceptsSecondaryToasts(client, "usr_unrelated")).IsFalse();
        await pc.SendLogAsync(B(GameLog.Quit(), at.AddSeconds(10)));
        await Assert.That(await Owner()).IsEqualTo(app.AccountId);
        await Assert.That(desktops.AcceptsSecondaryToasts(client, Other)).IsFalse();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_an_account_with_its_game_log_off_does_not_turn_off_the_other_clients()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.Users.Add(new User { Id = Other, DisplayName = "Second" });
            db.Accounts.Add(new Account { UserId = Other, LoggedInAt = DateTimeOffset.UtcNow, Settings = new AccountSettings { GameLogDisabled = true } });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync("pc-1989-off");
        await pc.GameRunningAsync(true);
        var at = Start;

        var result = await pc.SendLogAsync(
        [
            .. BothIn(app, at, First, Second, Other),
            A(GameLog.PlayerJoined("Ann", "usr_ann"), at.AddSeconds(4)),
            B(GameLog.PlayerJoined("Bob", "usr_bob"), at.AddSeconds(4)),
        ]);

        await Assert.That(result.Accepted).IsEqualTo(6);
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First]);
        await Assert.That(await OpenAsync(app, "usr_ann")).IsEquivalentTo([First]);
        await Assert.That(await OpenAsync(app, Other)).IsEmpty();
        await Assert.That(await OpenAsync(app, "usr_bob")).IsEmpty();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_two_clients_in_one_instance_store_it_once_and_the_last_to_leave_ends_it()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1989-shared");
        await pc.GameRunningAsync(true);
        var at = Start;
        const string video = "https://example.test/shared";

        await pc.SendLogAsync(
        [
            .. BothIn(app, at, First, First, Other),
            A(GameLog.PlayerJoined("Ann", "usr_ann"), at.AddSeconds(4)),
            B(GameLog.PlayerJoined("Ann", "usr_ann"), at.AddSeconds(4)),
            A(GameLog.PortalSpawn(), at.AddSeconds(5)),
            B(GameLog.PortalSpawn(), at.AddSeconds(5)),
            A(GameLog.VideoPlay(video), at.AddSeconds(6)),
            B(GameLog.VideoPlay(video), at.AddSeconds(7)),
            A(GameLog.Event("both saw this"), at.AddSeconds(8)),
            B(GameLog.Event("both saw this"), at.AddSeconds(8)),
        ]);

        await using (var db = app.CreateDbContext())
        {
            await Assert.That(await db.InstanceVisits.CountAsync(v => v.UserId == "usr_ann")).IsEqualTo(1);
            await Assert.That(await db.PortalSpawns.CountAsync(p => p.InstanceLocation == First)).IsEqualTo(1);
            await Assert.That(await db.VideoPlays.CountAsync(v => v.VideoUrl == video)).IsEqualTo(1);
            await Assert.That(await db.GameLogEvents.CountAsync(e => e.Data == "both saw this")).IsEqualTo(1);
        }

        // Leaving logs everyone left behind as leaving. They are still there with the other client.
        await pc.SendLogAsync(A(GameLog.PlayerLeft("Ann", "usr_ann"), at.AddSeconds(20)), A(GameLog.LocationDestination(Second), at.AddSeconds(20)));
        await Assert.That(await OpenAsync(app, "usr_ann")).IsEquivalentTo([First]);
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEmpty();
        await Assert.That(await OpenAsync(app, Other)).IsEquivalentTo([First]);

        // The one still there tells of the world from then on, and of the friend leaving.
        await pc.SendLogAsync(B(GameLog.PortalSpawn(), at.AddSeconds(25)), B(GameLog.PlayerLeft("Ann", "usr_ann"), at.AddSeconds(30)));
        await using var after = app.CreateDbContext();
        await Assert.That(await after.PortalSpawns.CountAsync(p => p.InstanceLocation == First)).IsEqualTo(2);
        await Assert.That((await after.InstanceVisits.SingleAsync(v => v.UserId == "usr_ann")).LeftAt).IsEqualTo(at.AddSeconds(30));
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_one_account_twice_in_an_instance_stays_until_both_clients_left()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1989-twice");
        await pc.GameRunningAsync(true);
        var at = Start;

        await pc.SendLogAsync(BothIn(app, at, First, First, app.AccountId!));
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First]);

        await pc.SendLogAsync(A(GameLog.Quit(), at.AddSeconds(10)));
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First]);

        await pc.SendLogAsync(B(GameLog.Quit(), at.AddSeconds(20)));
        await using var db = app.CreateDbContext();
        await Assert.That((await db.InstanceVisits.SingleAsync(v => v.UserId == app.AccountId && v.Source == VisitSource.GameLog)).LeftAt).IsEqualTo(at.AddSeconds(20));
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_client_that_crashes_ends_only_its_own_stay()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1989-crash");
        await pc.GameRunningAsync(true);
        var at = Start;
        await pc.SendLogAsync(BothIn(app, at, First, Second, app.AccountId!));

        // A log nobody spoke of ends nothing.
        await pc.SendLogAsync(GameLog.Closed().At(at.AddSeconds(5)).InFile("output_log_2025-01-01_00-00-00.txt"));
        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First, Second]);

        var result = await pc.SendLogAsync(A(GameLog.Closed(), at.AddSeconds(10)));

        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([Second]);
        await Assert.That(result.Actions.Any(a => a.ActionCase == ClientAction.ActionOneofCase.QuitVrchat)).IsFalse();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_crash_said_by_the_log_before_the_game_state_still_relaunches_where_it_was()
    {
        await using var app = await VrcxScenario.StartAsync();
        var relauncher = app.Services.GetRequiredService<CrashRelaunch>();
        relauncher.VrDelay = relauncher.DesktopDelay = TimeSpan.FromMilliseconds(100);
        await app.LoginAsync();
        await System.Net.Http.Json.HttpClientJsonExtensions.PutAsJsonAsync(app.Api, app.AccountPath("settings"), new { relaunchVrchatAfterCrash = true });
        await using var pc = await app.ConnectDesktopAsync("pc-1989-relaunch");
        await pc.GameStateAsync(running: true, steamVrRunning: true);
        await pc.SendLogAsync(GameLog.UserAuthenticated(app.AccountId!, "Me").InFile(LogA), GameLog.Location(First, "First").InFile(LogA));

        await pc.SendLogAsync(GameLog.Closed().InFile(LogA));
        await pc.GameStateAsync(running: false, steamVrRunning: true, closedGracefully: false);

        var launch = (await pc.NextActionAsync()).LaunchVrchat;
        await Assert.That(launch.LaunchUrl).IsEqualTo($"vrchat://launch?ref=vrcx.app&id={First}");
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_the_quit_fix_waits_for_the_last_client()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1989-quit");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(BothIn(app, Start, First, Second, app.AccountId!));

        var first = await pc.SendLogAsync(A(GameLog.Quit(), DateTimeOffset.UtcNow));
        var last = await pc.SendLogAsync(B(GameLog.Quit(), DateTimeOffset.UtcNow));

        await Assert.That(first.Actions.Any(a => a.ActionCase == ClientAction.ActionOneofCase.QuitVrchat)).IsFalse();
        await Assert.That(last.Actions.Any(a => a.ActionCase == ClientAction.ActionOneofCase.QuitVrchat)).IsTrue();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_reconnect_goes_on_with_both_logs()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var at = Start;
        await using (var pc = await app.ConnectDesktopAsync("pc-1989-again"))
        {
            await pc.GameRunningAsync(true);
            await pc.SendLogAsync(
            [
                .. BothIn(app, at, First, Second, Other),
                A(GameLog.PlayerJoined("Ann", "usr_ann"), at.AddSeconds(4)),
            ]);
        }

        // The account's sign-in line is not sent again: it is older than the resume point.
        await using var again = await app.ConnectDesktopAsync("pc-1989-again", signedInAs: app.AccountId);
        await again.GameRunningAsync(true);
        await Assert.That(again.Resume!.ConcurrentLogs).IsTrue();
        await Assert.That(again.Resume.OpenLogs).IsEquivalentTo([LogA, LogB]);
        await Assert.That(again.Resume.AccountId).IsEqualTo(app.AccountId);

        await again.SendLogAsync(B(GameLog.PlayerJoined("Bob", "usr_bob"), at.AddSeconds(20)), B(GameLog.Quit(), at.AddSeconds(30)));

        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([First]);
        await Assert.That(await OpenAsync(app, "usr_ann")).IsEquivalentTo([First]);
        await Assert.That(await OpenAsync(app, Other)).IsEmpty();
        await using var db = app.CreateDbContext();
        await Assert.That((await db.InstanceVisits.SingleAsync(v => v.UserId == "usr_bob")).InstanceLocation).IsEqualTo(Second);
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_resent_batch_of_two_logs_stores_nothing_twice()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-1989-resend");
        await pc.GameRunningAsync(true);
        var at = Start;
        LogEntry[] batch =
        [
            .. BothIn(app, at, First, Second, app.AccountId!),
            A(GameLog.Event("same words"), at.AddSeconds(5)),
            B(GameLog.Event("same words"), at.AddSeconds(5)),
        ];

        await pc.SendLogAsync(batch);
        await pc.SendLogAsync(batch);

        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.CountAsync(v => v.UserId == app.AccountId && v.Source == VisitSource.GameLog)).IsEqualTo(2);
        await Assert.That(await db.GameLogEvents.CountAsync(e => e.Data == "same words")).IsEqualTo(2);
    }

    // An agent from before this sends one log after another, whatever they are called.
    [Test, Issue(1989)]
    public async Task Issue_1989_an_older_agent_still_has_one_client_whatever_the_log_is_called()
    {
        await using var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        var older = Enum.GetValues<Capability>().Where(c => c is not (Capability.Unspecified or Capability.ConcurrentLogs));
        await using var pc = await app.ConnectDesktopAsync("pc-1989-older", capabilities: older);
        await pc.GameRunningAsync(true);

        await pc.SendLogAsync(BothIn(app, Start, First, Second, app.AccountId!));

        await Assert.That(await OpenAsync(app, app.AccountId!)).IsEquivalentTo([Second]);
    }
}
