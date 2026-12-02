using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using VRCX.Common.Features.StatusAutomation;
using VRCX.Common.VrcxDb;
using VRCX.Testing;
using VRCX.Testing.Desktop;
using VRCX.Testing.FakeVrchat;

namespace VRCX.API.IntegrationTests.Tests;

// Status automation by rules, against the fake VRChat: the game log comes from a fake PC, presence
// from the fake pipeline, the clock is the scenario's, and the loop and the minute's tick are run
// by hand (app.Jobs.StatusRulesAsync, StatusRulesTickAsync). The evaluation itself is covered rule
// by rule in Common.Tests/StatusRuleEvaluatorTests; these are the flows around it.
public sealed class StatusAutomationTests
{
    private const string Public = "wrld_sa_club:1~region(eu)";
    private const string Invite = "wrld_sa_home:2~private(usr_me)~region(eu)";

    /// <summary>Past the least time between two automated writes.</summary>
    private static readonly TimeSpan Spacing = StatusAutomationRunner.MinWriteSpacing + TimeSpan.FromSeconds(1);

    internal static StatusRule Rule(string id, string? status = null, string? description = null, bool? reply = null, StatusRuleConditions? when = null, int priority = 0) =>
        new() { Id = id, Name = id, Status = status, StatusDescription = description, InviteAutoReply = reply, Priority = priority, Conditions = when ?? new StatusRuleConditions() };

    internal static async Task SaveAsync(VrcxScenario app, StatusRule[]? time = null, StatusRule[]? context = null, string order = StatusRuleOrder.ContextFirst, bool enabled = true)
    {
        var body = new StatusAutomationSettings { Enabled = enabled, TimeZone = "UTC", Order = order, TimeRules = time ?? [], ContextRules = context ?? [] };
        var response = await app.Api.PutAsJsonAsync(app.AccountPath("status-automation"), body, JsonSerializerOptions.Web);
        await VrcxScenario.EnsureSuccessAsync(response, "saving the status rules");
    }

    /// <summary>A window from ten minutes after the scenario clock's now, an hour long, as "HH:mm" in UTC.</summary>
    internal static StatusRuleConditions WindowInTenMinutes(VrcxScenario app)
    {
        var start = app.Time.GetUtcNow().AddMinutes(10);
        return new StatusRuleConditions { TimeStart = start.ToString("HH:mm"), TimeEnd = start.AddMinutes(60).ToString("HH:mm") };
    }

    private static int Puts(VrcxScenario app) => app.Vrchat.CountOf("PUT", $"users/{app.AccountId}");
    private static string? Status(VrcxScenario app) => (string?)app.Vrchat.Me!.Json["status"];
    private static string? Description(VrcxScenario app) => (string?)app.Vrchat.Me!.Json["statusDescription"];
    private static StatusAutomationRunner Runner(VrcxScenario app) => app.Services.GetRequiredService<StatusAutomationRunner>();

    /// <summary>One pass of the loop, which must have had exactly this account to look at, and what it did.</summary>
    private static async Task<StatusRunOutcome> RunAsync(VrcxScenario app)
    {
        var results = await app.Jobs.StatusRulesAsync();
        await Assert.That(results.Count).IsEqualTo(1).Because("something should have asked for exactly one evaluation");
        return results[0].Outcome;
    }

    private static async Task<VrcxScenario> StartAsync(string status = "active", string description = "hello")
    {
        var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status(status, description));
        await app.LoginAsync();
        return app;
    }

    [Test]
    public async Task A_time_rule_turns_on_at_its_start_and_off_at_its_end()
    {
        await using var app = await StartAsync("active", "hello");
        await SaveAsync(app, time: [Rule("evening", "busy", "evening", when: WindowInTenMinutes(app))]);

        // Saved outside the window: the rule is looked at and claims nothing.
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Unchanged);
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(0);
        await Assert.That(Puts(app)).IsEqualTo(0);

        app.Time.Advance(TimeSpan.FromMinutes(11));
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(1);
        await Assert.That(Status(app)).IsEqualTo("busy");
        await Assert.That(Description(app)).IsEqualTo("evening");
        var sent = JsonDocument.Parse(app.Vrchat.RequestsTo("PUT", $"users/{app.AccountId}").Single().Body!).RootElement;
        await Assert.That(sent.GetProperty("status").GetString()).IsEqualTo("busy");
        await Assert.That(sent.GetProperty("statusDescription").GetString()).IsEqualTo("evening");

        // Inside the window every later tick finds it done.
        app.Time.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(0);

        // Past the end what was there before goes back.
        app.Time.Advance(TimeSpan.FromMinutes(60));
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(1);
        await Assert.That(Status(app)).IsEqualTo("active");
        await Assert.That(Description(app)).IsEqualTo("hello");
        await Assert.That(Puts(app)).IsEqualTo(2);
    }

    [Test]
    public async Task A_context_rule_beats_a_time_rule_unless_the_order_says_time_first()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"));
        await app.Jobs.StatusRulesAsync();

        var always = new StatusRuleConditions { Weekdays = [0, 1, 2, 3, 4, 5, 6] };
        var time = new[] { Rule("all week", "ask me", when: always) };
        var context = new[] { Rule("private", "busy", when: new StatusRuleConditions { InstanceTypes = ["invite"] }) };
        await SaveAsync(app, time, context);

        // In a public instance only the time rule matches.
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("ask me");

        // In an invite instance both do, and the context rule is asked first.
        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.Location(Invite, "Home"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("busy");

        // The other order, made explicit in the settings: the time rule has the status first.
        app.Time.Advance(Spacing);
        await SaveAsync(app, time, context, StatusRuleOrder.TimeFirst);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("ask me");
        await Assert.That(Puts(app)).IsEqualTo(3);
    }

    [Test]
    public async Task When_no_rule_claims_the_status_any_more_what_was_there_before_goes_back()
    {
        await using var app = await StartAsync("join me", "hi");
        await SaveAsync(app, context: [Rule("in game", "busy", "in game", when: new StatusRuleConditions { InInstance = true })]);
        await app.Jobs.StatusRulesAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await app.Jobs.StatusRulesAsync();

        await pc.SendLogAsync(GameLog.Location(Public, "Club"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("busy");
        await Assert.That(Description(app)).IsEqualTo("in game");

        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.Quit());
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("join me");
        await Assert.That(Description(app)).IsEqualTo("hi");

        // Nothing is held any more: turning the rules off writes nothing.
        app.Time.Advance(Spacing);
        await SaveAsync(app, enabled: false);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(Puts(app)).IsEqualTo(2);
    }

    [Test]
    public async Task Turning_the_rules_off_while_they_hold_the_status_puts_it_back()
    {
        await using var app = await StartAsync("join me", "hi");
        var rule = Rule("always", "busy", when: new StatusRuleConditions { InInstance = false });
        await SaveAsync(app, context: [rule]);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("busy");

        app.Time.Advance(Spacing);
        await SaveAsync(app, context: [rule], enabled: false);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("join me");
        await Assert.That(Description(app)).IsEqualTo("hi");
    }

    [Test]
    public async Task A_change_by_hand_becomes_the_new_baseline_and_is_not_written_over()
    {
        await using var app = await StartAsync("active", "hello");
        await SaveAsync(app, context: [Rule("in game", "busy", when: new StatusRuleConditions { InInstance = true })]);
        await app.Jobs.StatusRulesAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await app.Jobs.StatusRulesAsync();
        await pc.SendLogAsync(GameLog.Location(Public, "Club"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        app.Time.Advance(Spacing);

        // The user picks another status in the game; VRChat tells the server.
        app.Vrchat.Me!.Status("ask me", "hello");
        await app.Pipeline.UserUpdateAsync();
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Yielded);

        // The rule still matches, and whatever happens in the instance it is not written again.
        await pc.SendLogAsync(GameLog.PlayerJoined("Alice", "usr_sa_alice"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Unchanged);
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(0);
        await Assert.That(Status(app)).IsEqualTo("ask me");

        // The rule ends: the user's choice stays, there is nothing older to put back.
        await pc.SendLogAsync(GameLog.Quit());
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Unchanged);
        await Assert.That(Status(app)).IsEqualTo("ask me");
        await Assert.That(Puts(app)).IsEqualTo(1);

        // The next time it matches it applies again, and gives back the user's choice after.
        await pc.SendLogAsync(GameLog.Location(Public, "Club"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("busy");
        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.Quit());
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("ask me");
    }

    [Test]
    public async Task A_status_changed_through_this_server_is_a_change_by_hand_too()
    {
        await using var app = await StartAsync("active", "hello");
        await SaveAsync(app, context: [Rule("offline", "busy", when: new StatusRuleConditions { InInstance = false })]);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        app.Time.Advance(Spacing);

        // The sidebar's status menu: PUT me, which stores what VRChat answers.
        var response = await app.Api.PutAsJsonAsync(app.AccountPath("me"), new { status = "join me", statusDescription = "hello" });
        await VrcxScenario.EnsureSuccessAsync(response, "saving the status");
        var puts = Puts(app);

        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Yielded);
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(0);
        await Assert.That(Status(app)).IsEqualTo("join me");
        await Assert.That(Puts(app)).IsEqualTo(puts);
    }

    [Test]
    public async Task Entering_and_leaving_an_instance_asks_for_an_evaluation()
    {
        await using var app = await StartAsync();
        await SaveAsync(app, context: [Rule("in game", "busy", when: new StatusRuleConditions { InInstance = true })]);
        await app.Jobs.StatusRulesAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(Runner(app).Pending.Count).IsEqualTo(0);

        await pc.SendLogAsync(GameLog.Location(Public, "Club"));
        await Assert.That(Runner(app).Pending).Contains(app.AccountId!);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("busy");

        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.LocationDestination(Invite));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("active");
    }

    [Test]
    public async Task A_player_joining_or_leaving_asks_for_an_evaluation()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"), GameLog.PlayerJoined("Me", app.AccountId));
        await SaveAsync(app, context: [Rule("company", "ask me", when: new StatusRuleConditions { MinPlayers = 2 })]);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(Puts(app)).IsEqualTo(0);

        await pc.SendLogAsync(GameLog.PlayerJoined("Alice", "usr_sa_alice"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("ask me");

        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.PlayerLeft("Alice", "usr_sa_alice"));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("active");
    }

    [Test]
    public async Task The_game_starting_or_stopping_asks_for_an_evaluation()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await SaveAsync(app, context: [Rule("playing", "join me", when: new StatusRuleConditions { GameRunning = true })]);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(Puts(app)).IsEqualTo(0);

        await pc.GameRunningAsync(true);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("join me");

        app.Time.Advance(Spacing);
        await pc.GameRunningAsync(false);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("active");
    }

    [Test]
    public async Task A_friend_arriving_where_vrchat_says_the_account_is_asks_for_an_evaluation()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("active", "hello"));
        var alice = app.Vrchat.Friend("usr_sa_alice", "Alice");
        await app.LoginAsync();
        // No PC here: where the account is comes from VRChat's presence, as on a headset.
        await app.Pipeline.UserLocationAsync(Public);
        await SaveAsync(app, context: [Rule("with alice", "join me", when: new StatusRuleConditions { FriendIds = [alice.Id] })]);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(Puts(app)).IsEqualTo(0);
        await Assert.That(Runner(app).Pending.Count).IsEqualTo(0);

        await app.Pipeline.FriendLocationAsync(alice, Public);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("join me");

        // A friend moving somewhere else is nothing the account's rules could ask about.
        var bob = app.Vrchat.Friend("usr_sa_bob", "Bob");
        await app.Pipeline.FriendAddAsync(bob);
        await app.Jobs.StatusRulesAsync();
        await app.Pipeline.FriendLocationAsync(bob, Invite);
        await Assert.That(Runner(app).Pending.Count).IsEqualTo(0);

        app.Time.Advance(Spacing);
        await app.Pipeline.FriendOfflineAsync(alice);
        app.Time.Advance(VRCX.Common.Services.Ingestion.PresenceDebouncer.Delay + TimeSpan.FromSeconds(1));
        await app.Jobs.SweepPendingPresenceAsync();
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("active");
    }

    [Test]
    public async Task An_account_whose_rules_are_off_is_looked_at_once_and_then_left_alone()
    {
        await using var app = await StartAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"));
        var first = await app.Jobs.StatusRulesAsync();
        await Assert.That(first.All(r => r.Outcome == StatusRunOutcome.Skipped)).IsTrue();

        await pc.SendLogAsync(GameLog.PlayerJoined("Alice", "usr_sa_alice"), GameLog.Location(Invite, "Home"));
        await pc.GameRunningAsync(false);
        await Assert.That(Runner(app).Pending.Count).IsEqualTo(0);
        await Assert.That(await app.Jobs.StatusRulesTickAsync()).IsEqualTo(0);
        await Assert.That(Puts(app)).IsEqualTo(0);
    }

    [Test]
    public async Task The_alone_and_company_settings_run_as_before_until_the_rules_are_turned_on()
    {
        await using var app = await StartAsync("active", "hello");
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"), GameLog.PlayerJoined("Me", app.AccountId));
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoStateChangeEnabled = true, autoStateChangeAloneStatus = "join me", autoStateChangeCompanyStatus = "busy" });

        // Rules that are stored but not turned on change nothing about the original's switch.
        await SaveAsync(app, context: [Rule("in game", "ask me", when: new StatusRuleConditions { InInstance = true })], enabled: false);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(await app.Jobs.AutoStatusAsync()).IsEqualTo("join me");
        await pc.SendLogAsync(GameLog.PlayerJoined("Alice", "usr_sa_alice"));
        await app.Jobs.StatusRulesAsync();
        await Assert.That(await app.Jobs.AutoStatusAsync()).IsEqualTo("busy");
        await Assert.That(Puts(app)).IsEqualTo(2);

        // Turned on, the rules decide and the original's loop stands back.
        app.Time.Advance(Spacing);
        await SaveAsync(app, context: [Rule("in game", "ask me", when: new StatusRuleConditions { InInstance = true })]);
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("ask me");
        await Assert.That(await app.Jobs.AutoStatusAsync()).IsNull();
        await Assert.That(Puts(app)).IsEqualTo(3);

        // And off again, the alone/company settings are back in charge, still as they were saved.
        app.Time.Advance(Spacing);
        await SaveAsync(app, enabled: false);
        await app.Jobs.StatusRulesAsync();
        await Assert.That(await app.Jobs.AutoStatusAsync()).IsNull();
        await Assert.That(Status(app)).IsEqualTo("busy");
        var settings = await app.GetJsonAsync(app.AccountPath("settings"));
        await Assert.That(settings.GetProperty("autoStateChangeEnabled").GetBoolean()).IsTrue();
        await Assert.That(settings.GetProperty("autoStateChangeCompanyStatus").GetString()).IsEqualTo("busy");
    }

    [Test]
    public async Task A_rule_turns_the_answering_of_invite_requests_off_and_on()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe();
        var alice = app.Vrchat.Friend("usr_sa_alice", "Alice");
        app.Vrchat.FavoriteGroup("friend", "group_0");
        app.Vrchat.Favorite("friend", alice.Id, "group_0");
        app.Vrchat.World("wrld_sa_club", "Club");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"), GameLog.PlayerJoined("Me", app.AccountId));
        var invite = $"invite/{alice.Id}";

        // The account's own setting is off, and a rule says to answer while in an instance.
        await SaveAsync(app, context: [Rule("answer", reply: true, when: new StatusRuleConditions { InInstance = true })]);
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", alice));
        await Assert.That(app.Vrchat.CountOf("POST", invite)).IsEqualTo(1);

        // The setting on, and a rule says not to.
        await app.Api.PutAsJsonAsync(app.AccountPath("settings"), new { autoAcceptInviteRequests = "All Favorites" });
        await SaveAsync(app, context: [Rule("quiet", reply: false, when: new StatusRuleConditions { InInstance = true })]);
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", alice));
        await Assert.That(app.Vrchat.CountOf("POST", invite)).IsEqualTo(1);

        // No rule claims it: the setting decides, as it always did.
        await SaveAsync(app, context: [Rule("elsewhere", reply: false, when: new StatusRuleConditions { InstanceTypes = ["invite"] })]);
        await app.Pipeline.NotificationAsync(app.Vrchat.Notification("requestInvite", alice));
        await Assert.That(app.Vrchat.CountOf("POST", invite)).IsEqualTo(2);
        // None of it touched the status.
        await app.Jobs.StatusRulesAsync();
        await Assert.That(Puts(app)).IsEqualTo(0);
    }

    [Test]
    public async Task The_rules_are_read_back_as_saved_and_a_rule_the_server_does_not_accept_is_refused()
    {
        await using var app = await StartAsync();
        var empty = await app.GetJsonAsync(app.AccountPath("status-automation"));
        await Assert.That(empty.GetProperty("enabled").GetBoolean()).IsFalse();
        await Assert.That(empty.GetProperty("order").GetString()).IsEqualTo("contextFirst");
        await Assert.That(empty.GetProperty("timeRules").GetArrayLength()).IsEqualTo(0);

        var body = new
        {
            enabled = true,
            timeZone = "Europe/Oslo",
            order = "timeFirst",
            timeRules = new[] { new { id = "t1", name = " Evenings ", priority = 0, status = "ask me", conditions = new { timeStart = "18:00", timeEnd = "02:00", weekdays = new[] { 5, 6 } } } },
            contextRules = new[] { new { id = "c1", name = "Friends", priority = 0, stopProcessing = true, statusDescription = "with friends", inviteAutoReply = true, conditions = new { minFriends = 1, friendGroups = new[] { "local:Close" } } } },
        };
        var saved = await app.Api.PutAsJsonAsync(app.AccountPath("status-automation"), body);
        await Assert.That(saved.StatusCode).IsEqualTo(HttpStatusCode.OK);
        var stored = await app.GetJsonAsync(app.AccountPath("status-automation"));
        await Assert.That(stored.GetProperty("timeZone").GetString()).IsEqualTo("Europe/Oslo");
        await Assert.That(stored.GetProperty("order").GetString()).IsEqualTo("timeFirst");
        var evenings = stored.GetProperty("timeRules")[0];
        await Assert.That(evenings.GetProperty("name").GetString()).IsEqualTo("Evenings");
        await Assert.That(evenings.GetProperty("enabled").GetBoolean()).IsTrue();
        await Assert.That(evenings.GetProperty("conditions").GetProperty("weekdays").GetArrayLength()).IsEqualTo(2);
        var friends = stored.GetProperty("contextRules")[0];
        await Assert.That(friends.GetProperty("stopProcessing").GetBoolean()).IsTrue();
        // A field the rule leaves alone is not in the answer at all.
        await Assert.That(friends.TryGetProperty("status", out _)).IsFalse();
        await Assert.That(friends.GetProperty("inviteAutoReply").GetBoolean()).IsTrue();

        var refused = await app.Api.PutAsJsonAsync(app.AccountPath("status-automation"), new { enabled = true, timeZone = "Mars/Olympus" });
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>();
        await Assert.That(problem.GetProperty("type").GetString()).IsEqualTo("StatusAutomation.Invalid");
        var tooLong = await app.Api.PutAsJsonAsync(app.AccountPath("status-automation"), new { contextRules = new[] { new { id = "x", statusDescription = new string('x', 33) } } });
        await Assert.That(tooLong.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
        // The refused saves left what was stored.
        await Assert.That((await app.GetJsonAsync(app.AccountPath("status-automation"))).GetProperty("timeZone").GetString()).IsEqualTo("Europe/Oslo");

        var missing = await app.Api.GetAsync("/1/accounts/usr_nobody/status-automation");
        await Assert.That(missing.StatusCode).IsEqualTo(HttpStatusCode.NotFound);
    }

    [Test]
    public async Task The_preview_says_which_rule_claims_which_field_and_why_the_others_do_not()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("active", "hello"));
        var alice = app.Vrchat.Friend("usr_sa_alice", "Alice");
        await app.LoginAsync();
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"), GameLog.PlayerJoined("Me", app.AccountId), GameLog.PlayerJoined("Alice", alice.Id));
        app.Vrchat.ClearRequests();

        // An unsaved draft: nothing is stored, nothing is sent to VRChat.
        var draft = new StatusAutomationSettings
        {
            Enabled = true,
            TimeZone = "UTC",
            ContextRules =
            [
                Rule("private", "busy", when: new StatusRuleConditions { InstanceTypes = ["invite"], MinFriends = 3 }, priority: 0),
                Rule("friends", "join me", "with friends", when: new StatusRuleConditions { MinFriends = 1, GameRunning = true }, priority: 1),
                Rule("fallback", "ask me", reply: false, priority: 2),
            ],
        };
        var response = await app.Api.PostAsJsonAsync(app.AccountPath("status-automation/preview"), draft, JsonSerializerOptions.Web);
        await VrcxScenario.EnsureSuccessAsync(response, "preview");
        var preview = await response.Content.ReadFromJsonAsync<JsonElement>();

        var evaluation = preview.GetProperty("evaluation");
        await Assert.That(evaluation.GetProperty("status").GetProperty("value").GetString()).IsEqualTo("join me");
        await Assert.That(evaluation.GetProperty("status").GetProperty("ruleId").GetString()).IsEqualTo("friends");
        await Assert.That(evaluation.GetProperty("statusDescription").GetProperty("value").GetString()).IsEqualTo("with friends");
        await Assert.That(evaluation.GetProperty("inviteAutoReply").GetProperty("ruleId").GetString()).IsEqualTo("fallback");
        var rules = evaluation.GetProperty("rules").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        await Assert.That(rules["private"].GetProperty("outcome").GetString()).IsEqualTo("failed");
        await Assert.That(rules["private"].GetProperty("failed").EnumerateArray().Select(f => f.GetString()!)).IsEquivalentTo(new[] { "instanceTypes", "minFriends" });
        await Assert.That(rules["friends"].GetProperty("claimed").EnumerateArray().Select(f => f.GetString()!)).IsEquivalentTo(new[] { "status", "statusDescription" });
        await Assert.That(rules["fallback"].GetProperty("claimed").EnumerateArray().Select(f => f.GetString()!)).IsEquivalentTo(new[] { "inviteAutoReply" });

        var context = preview.GetProperty("context");
        await Assert.That(context.GetProperty("gameRunning").GetBoolean()).IsTrue();
        await Assert.That(context.GetProperty("location").GetString()).IsEqualTo(Public);
        await Assert.That(context.GetProperty("instanceType").GetString()).IsEqualTo("public");
        await Assert.That(context.GetProperty("players").GetInt32()).IsEqualTo(2);
        await Assert.That(context.GetProperty("friends").GetInt32()).IsEqualTo(1);
        await Assert.That(preview.GetProperty("currentStatus").GetString()).IsEqualTo("active");
        await Assert.That(preview.GetProperty("active").GetBoolean()).IsFalse();

        await Assert.That(app.Vrchat.Requests.Count).IsEqualTo(0);
        await Assert.That((await app.GetJsonAsync(app.AccountPath("status-automation"))).GetProperty("contextRules").GetArrayLength()).IsEqualTo(0);

        // Without a body it is the stored rules that are tried.
        var stored = await app.Api.PostAsync(app.AccountPath("status-automation/preview"), null);
        await VrcxScenario.EnsureSuccessAsync(stored, "preview of the stored rules");
        await Assert.That((await stored.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("evaluation").GetProperty("rules").GetArrayLength()).IsEqualTo(0);

        var refused = await app.Api.PostAsJsonAsync(app.AccountPath("status-automation/preview"), new { order = "sideways" });
        await Assert.That(refused.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    // The rules ask where the account is as the Player List has it (CurrentLocations): the game log's
    // stay while the PC says the game runs, VRChat's later move when no PC says so.
    [Test]
    public async Task The_rules_see_the_game_logs_stay_while_the_game_runs_and_vrchats_later_move_when_no_pc_says_so()
    {
        await using var app = await StartAsync();
        var pc = await app.ConnectDesktopAsync("pc-sa-running");
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club").At(app.Time.GetUtcNow()));
        app.Time.Advance(TimeSpan.FromHours(2));
        await app.Pipeline.UserLocationAsync(Invite);

        async Task<string?> LocationAsync()
        {
            var response = await app.Api.PostAsync(app.AccountPath("status-automation/preview"), null);
            await VrcxScenario.EnsureSuccessAsync(response, "preview");
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("context").GetProperty("location").GetString();
        }
        await Assert.That(await LocationAsync()).IsEqualTo(Public);

        await pc.DisposeAsync();
        await Assert.That(await VrcxScenario.EventuallyAsync(async () => await LocationAsync() == Invite, TimeSpan.FromSeconds(5))).IsTrue();

        await using var back = await app.ConnectDesktopAsync("pc-sa-running");
        await back.GameRunningAsync(true);
        await Assert.That(await LocationAsync()).IsEqualTo(Public);
    }

    [Test]
    public async Task Favorite_groups_of_friends_and_of_the_world_are_conditions_too()
    {
        await using var app = await VrcxScenario.StartAsync();
        app.Vrchat.SetMe(configure: u => u.Status("active", "hello"));
        var alice = app.Vrchat.Friend("usr_sa_alice", "Alice");
        app.Vrchat.FavoriteGroup("friend", "group_1");
        app.Vrchat.Favorite("friend", alice.Id, "group_1");
        app.Vrchat.FavoriteGroup("world", "worlds2");
        app.Vrchat.Favorite("world", app.Vrchat.World("wrld_sa_club", "Club").Id, "worlds2");
        await app.LoginAsync();
        await using (var db = app.CreateDbContext())
        {
            db.LocalFavorites.Add(new LocalFavorite { OwnerUserId = app.AccountId!, Type = FavoriteType.World, GroupName = "Chill", TargetId = "wrld_sa_home", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        }
        await using var pc = await app.ConnectDesktopAsync();
        await pc.GameRunningAsync(true);
        await pc.SendLogAsync(GameLog.Location(Public, "Club"), GameLog.PlayerJoined("Me", app.AccountId));
        await SaveAsync(app, context:
        [
            Rule("close friends", "join me", when: new StatusRuleConditions { FriendGroups = ["friend:group_1"] }, priority: 0),
            Rule("favorite world", description: "favorite world", when: new StatusRuleConditions { WorldGroups = ["world:worlds2"] }, priority: 1),
            Rule("chill world", "ask me", when: new StatusRuleConditions { WorldGroups = ["local:Chill"] }, priority: 2),
        ]);

        // The world is in the VRChat group; no friend from the friend group is here yet.
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("active");
        await Assert.That(Description(app)).IsEqualTo("favorite world");

        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.PlayerJoined("Alice", alice.Id));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("join me");

        // Another world, in the local group only.
        app.Time.Advance(Spacing);
        await pc.SendLogAsync(GameLog.Location(Invite, "Home"), GameLog.PlayerJoined("Me", app.AccountId));
        await Assert.That(await RunAsync(app)).IsEqualTo(StatusRunOutcome.Written);
        await Assert.That(Status(app)).IsEqualTo("ask me");
        await Assert.That(Description(app)).IsEqualTo("hello");
    }
}
