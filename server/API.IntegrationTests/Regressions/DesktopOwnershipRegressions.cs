using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Live;
using VRCX.Common.Services.Live;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;

namespace VRCX.API.IntegrationTests.Regressions;

/// <summary>
/// Upstream #1989: a PC has one Discord, one set of agent settings and one VRChat URL pipe. They
/// follow one account, change hands with it, and what is asked for one account never reaches the other's game.
/// </summary>
[Category("Regression")]
public sealed class DesktopOwnershipRegressions
{
    private const string First = "wrld_first:1~region(eu)";
    private const string Second = "wrld_second:2~region(eu)";
    private const string LogA = "output_log_2026-01-01_10-00-00.txt";
    private const string LogB = "output_log_2026-01-01_10-05-00.txt";
    private const string Other = "usr_second_account";
    private const string Link = "vrchat://launch?ref=vrcx.app&id=" + First;

    private static LogEntry A(LogEntry entry) => entry.InFile(LogA);
    private static LogEntry B(LogEntry entry) => entry.InFile(LogB);

    /// <summary>Logged in, with a second account that has these settings.</summary>
    private static async Task<VrcxScenario> StartAsync(AccountSettings? mine = null, AccountSettings? others = null)
    {
        var app = await VrcxScenario.StartAsync();
        await app.LoginAsync();
        await using var db = app.CreateDbContext();
        db.Users.Add(new User { Id = Other, DisplayName = "Second", Status = "active" });
        db.Accounts.Add(new Account { UserId = Other, LoggedInAt = DateTimeOffset.UtcNow, Settings = others ?? new AccountSettings() });
        if (mine is not null) (await db.Accounts.SingleAsync(a => a.UserId == app.AccountId)).Settings = mine;
        await db.SaveChangesAsync();
        return app;
    }

    private static Task<LogBatchResult> BothPlayAsync(VrcxScenario app, FakeDesktop pc) => pc.SendLogAsync(
        A(GameLog.UserAuthenticated(app.AccountId!, "Me")), A(GameLog.Location(First, "First")),
        B(GameLog.UserAuthenticated(Other, "Second")), B(GameLog.Location(Second, "Second")));

    [Test, Issue(1989)]
    public async Task Issue_1989_an_instance_is_not_opened_while_another_accounts_game_could_take_it()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-open");
        await pc.GameRunningAsync(true);
        await BothPlayAsync(app, pc);

        var refused = await app.Api.PostAsJsonAsync(app.AccountPath("game/open"), new { url = Link });
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.Conflict);
        await Assert.That(await refused.Content.ReadAsStringAsync()).Contains("Desktop.OtherAccountRunning");
        await pc.PingAsync();
        await Assert.That(pc.Received.Any(m => m.Action?.ActionCase == ClientAction.ActionOneofCase.OpenInstance)).IsFalse();

        // Alone again, the account's game is the one that answers.
        await pc.SendLogAsync(B(GameLog.Quit()));
        var opening = app.Api.PostAsJsonAsync(app.AccountPath("game/open"), new { url = Link });
        var action = await NextAsync(pc, ClientAction.ActionOneofCase.OpenInstance);
        await Assert.That(action.OpenInstance.LaunchUrl).IsEqualTo(Link);
        await pc.CompleteAsync(action);
        await Assert.That((await opening).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_one_account_in_two_clients_still_opens_instances()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-open-same");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(
            A(GameLog.UserAuthenticated(app.AccountId!, "Me")), A(GameLog.Location(First, "First")),
            B(GameLog.UserAuthenticated(app.AccountId!, "Me")), B(GameLog.Location(Second, "Second")));

        var opening = app.Api.PostAsJsonAsync(app.AccountPath("game/open"), new { url = Link });
        await pc.CompleteAsync(await NextAsync(pc, ClientAction.ActionOneofCase.OpenInstance));
        await Assert.That((await opening).StatusCode).IsEqualTo(HttpStatusCode.NoContent);
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_of_an_accounts_pcs_the_one_its_game_runs_on_is_asked()
    {
        await using var app = await StartAsync();
        await using var playing = await app.ConnectDesktopAsync("pc-playing");
        await playing.GameRunningAsync(true);
        await playing.SendLogAsync(GameLog.Location(First, "First"));
        await using var idle = await app.ConnectDesktopAsync("pc-idle");
        await idle.GameRunningAsync(false);

        var status = await app.GetJsonAsync(app.AccountPath("desktop"));

        await Assert.That(status.GetProperty("clientId").GetString()).IsEqualTo("pc-playing");
        await Assert.That(status.GetProperty("gameRunning").GetBoolean()).IsTrue();

        // Once it no longer plays there, the one that connected last, as before.
        await playing.GameRunningAsync(false);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("desktop"))).GetProperty("clientId").GetString()).IsEqualTo("pc-idle");
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_second_account_on_a_pc_is_not_sent_to_an_unrelated_one()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync("pc-shared");
        await pc.GameRunningAsync(true);
        await BothPlayAsync(app, pc);
        // A PC whose log has named nobody, which any account without a PC of its own may use.
        await using (var db = app.CreateDbContext())
        {
            db.GameLogClients.Add(new GameLogClient { ClientId = "pc-nobody", FirstSeenAt = DateTimeOffset.UtcNow, LastSeenAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        var nobody = desktops.Attach(new ClientHello { ClientId = "pc-nobody" }, (_, _) => Task.CompletedTask);
        try
        {
            await Assert.That((await app.GetJsonAsync("/1/accounts/usr_nowhere/desktop")).GetProperty("clientId").GetString()).IsEqualTo("pc-nobody");
            await Assert.That((await app.GetJsonAsync($"/1/accounts/{Other}/desktop")).GetProperty("connected").GetBoolean()).IsFalse();
        }
        finally { desktops.Detach("pc-nobody", nobody); }
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_the_agents_settings_change_hands_with_the_pc()
    {
        await using var app = await StartAsync(
            mine: new AccountSettings { UgcFolderPath = "D:/first", AutoSweepVrchatCache = true },
            others: new AccountSettings { UgcFolderPath = "D:/second" });
        await using var pc = await app.ConnectDesktopAsync("pc-settings-owner");
        await pc.GameRunningAsync(true);

        // The second account starts beside the first: the PC and its settings stay the first one's.
        await BothPlayAsync(app, pc);
        await Assert.That(pc.Received.Count(m => m.Action?.ActionCase == ClientAction.ActionOneofCase.ApplyAgentSettings)).IsEqualTo(1);

        await pc.SendLogAsync(A(GameLog.Quit()));
        var second = await pc.NextAgentSettingsAsync();
        await Assert.That((second.UgcFolder, second.AutoSweepCache)).IsEqualTo(("D:/second", false));

        // An account this server does not know goes on with nobody's settings.
        await pc.SendLogAsync(B(GameLog.UserAuthenticated("usr_unknown_here", "Third")));
        await Assert.That((await pc.NextAgentSettingsAsync()).UgcFolder).IsEqualTo("");
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_an_account_with_its_log_off_does_not_keep_it_off_for_the_next()
    {
        await using var app = await StartAsync(mine: new AccountSettings { GameLogDisabled = true });
        await using (await app.ConnectDesktopAsync("pc-log-off")) { }
        await using var pc = await app.ConnectDesktopAsync("pc-log-off");
        await Assert.That((await pc.NextAgentSettingsAsync()).GameLogDisabled).IsTrue();
        await pc.GameRunningAsync(true);
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        await Assert.That(desktops.Get("pc-log-off")!.GameRunning).IsFalse();

        // The same client signs in to the other account.
        await pc.SendLogAsync(A(GameLog.UserAuthenticated(Other, "Second")));
        await Assert.That((await pc.NextAgentSettingsAsync()).GameLogDisabled).IsFalse();
        await pc.SendLogAsync(A(GameLog.Location(Second, "Second")));

        await Assert.That(desktops.Get("pc-log-off")!.GameRunning).IsTrue();
        await Assert.That((desktops.IsPlaying(Other), desktops.IsPlaying(app.AccountId!))).IsEqualTo((true, false));
        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == Other && v.InstanceLocation == Second && v.LeftAt == null)).IsTrue();
        await Assert.That((await db.GameLogClients.SingleAsync(c => c.ClientId == "pc-log-off")).AccountId).IsEqualTo(Other);
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_with_one_log_off_and_one_on_only_the_other_accounts_game_counts()
    {
        await using var app = await StartAsync(mine: new AccountSettings { GameLogDisabled = true });
        await using (await app.ConnectDesktopAsync("pc-log-half")) { }
        await using var pc = await app.ConnectDesktopAsync("pc-log-half");
        await pc.NextAgentSettingsAsync();
        await pc.GameRunningAsync(true);

        await BothPlayAsync(app, pc);

        await Assert.That((await pc.NextAgentSettingsAsync()).GameLogDisabled).IsFalse();
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        await Assert.That((desktops.IsPlaying(Other), desktops.IsPlaying(app.AccountId!))).IsEqualTo((true, false));
        await using var db = app.CreateDbContext();
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == Other && v.Source == VisitSource.GameLog)).IsTrue();
        await Assert.That(await db.InstanceVisits.AnyAsync(v => v.UserId == app.AccountId && v.Source == VisitSource.GameLog)).IsFalse();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_two_clients_crashing_together_relaunch_the_last_one_in_its_own_instance()
    {
        await using var app = await StartAsync(others: new AccountSettings { RelaunchVrchatAfterCrash = true });
        var relauncher = app.Services.GetRequiredService<CrashRelaunch>();
        relauncher.VrDelay = relauncher.DesktopDelay = TimeSpan.FromMilliseconds(100);
        await using var pc = await app.ConnectDesktopAsync("pc-crash-both");
        await pc.GameStateAsync(running: true, steamVrRunning: true);
        await BothPlayAsync(app, pc);

        // The first account, whose PC it was, does not relaunch. It is not asked about the other's instance.
        await pc.SendLogAsync(A(GameLog.Closed()), B(GameLog.Closed()));
        await pc.GameStateAsync(running: false, steamVrRunning: true, closedGracefully: false);

        var launch = await NextAsync(pc, ClientAction.ActionOneofCase.LaunchVrchat);
        await Assert.That(launch.LaunchVrchat.LaunchUrl).IsEqualTo($"vrchat://launch?ref=vrcx.app&id={Second}");
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_discord_shows_the_pcs_account_and_clears_when_the_next_one_shows_none()
    {
        await using var app = await StartAsync(mine: new AccountSettings { DiscordActive = true, DiscordInstance = true });
        await using var pc = await app.ConnectDesktopAsync("pc-discord-owner");
        await pc.GameRunningAsync(true);
        // The first client is in desktop mode, the second in VR: the presence is the first one's.
        await pc.SendLogAsync(
            A(GameLog.UserAuthenticated(app.AccountId!, "Me")), A(GameLog.DesktopMode()), A(GameLog.Location(First, "First")),
            B(GameLog.UserAuthenticated(Other, "Second")), B(GameLog.OpenVrInit()), B(GameLog.Location(Second, "Second")));
        var shown = await PresenceAsync(pc);
        await Assert.That((shown.Active, shown.PartyId)).IsEqualTo((true, "wrld_first:1"));
        await Assert.That(shown.State).Contains("(Desktop)");

        await pc.SendLogAsync(A(GameLog.Quit()));
        while (shown.Active) shown = await PresenceAsync(pc);
        await Assert.That(shown.Active).IsFalse();
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_reconnected_agent_is_sent_the_presence_again()
    {
        await using var app = await StartAsync(mine: new AccountSettings { DiscordActive = true, DiscordInstance = true });
        await using (var pc = await app.ConnectDesktopAsync("pc-discord-again"))
        {
            await pc.GameRunningAsync(true);
            await pc.SendLogAsync(A(GameLog.UserAuthenticated(app.AccountId!, "Me")), A(GameLog.Location(First, "First")));
            await Assert.That((await PresenceAsync(pc)).Active).IsTrue();
        }

        // An agent that restarted, or lost its connection, shows nothing until it is told again.
        await using var again = await app.ConnectDesktopAsync("pc-discord-again");
        await again.GameRunningAsync(true);
        await Assert.That((await PresenceAsync(again)).PartyId).IsEqualTo("wrld_first:1");
    }

    [Test, Issue(1989)]
    public async Task Issue_1989_a_replaced_connection_no_longer_speaks_for_the_pc()
    {
        await using var app = await StartAsync();
        var desktops = app.Services.GetRequiredService<DesktopClients>();
        var hello = new ClientHello { ClientId = "pc-replaced" };
        var before = desktops.Attach(hello, (_, _) => Task.CompletedTask);
        var after = desktops.Attach(hello, (_, _) => Task.CompletedTask);
        desktops.SetGameState("pc-replaced", after, new GameState { Running = true });
        var none = new HashSet<string>();

        desktops.SetPlaying("pc-replaced", after, [new PlayedInstance(Other, Second, none)]);
        desktops.SetPlaying("pc-replaced", before, [new PlayedInstance(app.AccountId, First, none)]);

        await Assert.That((desktops.IsPlaying(Other), desktops.IsPlaying(app.AccountId!))).IsEqualTo((true, false));
        await Assert.That(await desktops.PostAsync("pc-replaced", before, new ClientAction(), CancellationToken.None)).IsFalse();
        await Assert.That(await desktops.PostAsync("pc-replaced", after, new ClientAction(), CancellationToken.None)).IsTrue();
        desktops.Detach("pc-replaced", after);
    }

    /// <summary>The next action of one kind, past the others a shared PC is sent (the quit fix, Discord).</summary>
    private static async Task<ClientAction> NextAsync(FakeDesktop pc, ClientAction.ActionOneofCase kind) =>
        (await pc.NextAsync(m => m.Action?.ActionCase == kind, what: kind.ToString())).Action;

    private static async Task<DiscordPresence> PresenceAsync(FakeDesktop pc) =>
        (await NextAsync(pc, ClientAction.ActionOneofCase.SetDiscordPresence)).SetDiscordPresence;
}
