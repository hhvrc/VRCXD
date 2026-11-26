using VRCX.Common.Features.StatusAutomation;
using VRCX.Common.VrcxDb;

namespace VRCX.Common.Tests;

// The status rules' evaluation and the plan of what to write and remember: the two pieces of
// Common/Features/StatusAutomation that are plain logic with nothing behind them.
public class StatusRuleEvaluatorTests
{
    // A Wednesday, 09:30 UTC.
    private static readonly DateTimeOffset Now = new(2026, 10, 14, 9, 30, 0, TimeSpan.Zero);

    private static readonly StatusRuleContext Nowhere = new();

    private static StatusRuleContext Instance(string type = "public", int players = 1, int friends = 0, string? group = null,
        string[]? present = null, string[]? friendGroups = null, string[]? worldGroups = null, bool running = true) => new()
        {
            GameRunning = running,
            Location = "wrld_x:1",
            WorldId = "wrld_x",
            InstanceType = type,
            GroupId = group,
            Players = players,
            Friends = friends,
            PresentUserIds = (present ?? []).ToHashSet(),
            PresentFriendGroups = (friendGroups ?? []).ToHashSet(),
            WorldGroups = (worldGroups ?? []).ToHashSet(),
        };

    private static StatusRule Rule(string id, string? status = "busy", string? description = null, bool? reply = null, int priority = 0,
        bool enabled = true, bool stop = false, StatusRuleConditions? when = null) => new()
        {
            Id = id, Name = id, Status = status, StatusDescription = description, InviteAutoReply = reply, Priority = priority,
            Enabled = enabled, StopProcessing = stop, Conditions = when ?? new StatusRuleConditions(),
        };

    private static StatusRuleConditions Window(string start, string end, params int[] days) => new() { TimeStart = start, TimeEnd = end, Weekdays = days };

    private static StatusAutomationSettings Settings(StatusRule[]? time = null, StatusRule[]? context = null, string zone = "", string order = StatusRuleOrder.ContextFirst) =>
        new() { Enabled = true, TimeZone = zone, Order = order, TimeRules = time ?? [], ContextRules = context ?? [] };

    private static StatusRuleEvaluation Evaluate(StatusAutomationSettings settings, StatusRuleContext? context = null, DateTimeOffset? at = null) =>
        StatusRuleEvaluator.Evaluate(settings, context ?? Nowhere, at ?? Now);

    private static bool Matches(StatusRuleConditions when, StatusRuleContext? context = null, DateTimeOffset? at = null, string zone = "") =>
        Evaluate(Settings(context: [Rule("r", when: when)], zone: zone), context, at).Status is not null;

    private static DateTimeOffset Utc(int year, int month, int day, int hour, int minute = 0) => new(year, month, day, hour, minute, 0, TimeSpan.Zero);

    [Test]
    public async Task No_rules_claim_nothing()
    {
        var result = Evaluate(Settings());
        await Assert.That(result.Status).IsNull();
        await Assert.That(result.StatusDescription).IsNull();
        await Assert.That(result.InviteAutoReply).IsNull();
        await Assert.That(result.Rules.Count).IsEqualTo(0);
    }

    [Test]
    public async Task The_lower_priority_number_claims_first_and_equal_priorities_keep_the_lists_order()
    {
        var byPriority = Evaluate(Settings(context: [Rule("late", "busy", priority: 5), Rule("early", "ask me", priority: 1)]));
        await Assert.That(byPriority.Status!.RuleId).IsEqualTo("early");
        await Assert.That(byPriority.Status.Value).IsEqualTo("ask me");

        var byPosition = Evaluate(Settings(context: [Rule("first", "busy"), Rule("second", "ask me")]));
        await Assert.That(byPosition.Status!.RuleId).IsEqualTo("first");
    }

    [Test]
    public async Task A_later_rule_claims_only_the_fields_nobody_claimed()
    {
        var result = Evaluate(Settings(context:
        [
            Rule("status", "busy", priority: 0),
            Rule("both", "join me", description: "come in", reply: true, priority: 1),
        ]));

        await Assert.That(result.Status!.RuleId).IsEqualTo("status");
        await Assert.That(result.StatusDescription!.RuleId).IsEqualTo("both");
        await Assert.That(result.StatusDescription.Value).IsEqualTo("come in");
        await Assert.That(result.InviteAutoReply!.Value).IsTrue();
        await Assert.That(result.Rules.Single(r => r.Id == "both").Claimed).IsEquivalentTo(new[] { "statusDescription", "inviteAutoReply" });
    }

    [Test]
    public async Task Stop_processing_ends_the_evaluation_in_both_lists_only_when_the_rule_matches()
    {
        var stopping = Settings(
            context: [Rule("stop", "busy", stop: true), Rule("after", status: null, description: "later", priority: 1)],
            time: [Rule("evening", status: null, reply: false, when: Window("00:00", "23:59"))]);
        var result = Evaluate(stopping);
        await Assert.That(result.Status!.RuleId).IsEqualTo("stop");
        await Assert.That(result.StatusDescription).IsNull();
        await Assert.That(result.InviteAutoReply).IsNull();
        await Assert.That(result.Rules.Where(r => r.Outcome == StatusRuleOutcome.NotReached).Select(r => r.Id)).IsEquivalentTo(new[] { "after", "evening" });

        // The same rule not matching stops nothing.
        var missing = Settings(context: [Rule("stop", "busy", stop: true, when: new() { GameRunning = true }), Rule("after", status: null, description: "later", priority: 1)]);
        await Assert.That(Evaluate(missing).StatusDescription!.Value).IsEqualTo("later");
    }

    [Test]
    public async Task A_disabled_rule_claims_nothing_and_stops_nothing()
    {
        var result = Evaluate(Settings(context: [Rule("off", "busy", enabled: false, stop: true), Rule("on", "ask me", priority: 1)]));
        await Assert.That(result.Status!.RuleId).IsEqualTo("on");
        await Assert.That(result.Rules.Single(r => r.Id == "off").Outcome).IsEqualTo(StatusRuleOutcome.Disabled);
    }

    [Test]
    public async Task Context_rules_are_asked_before_time_rules_unless_the_order_says_time_first()
    {
        var time = new[] { Rule("evenings", "ask me", when: Window("00:00", "23:59")) };
        var context = new[] { Rule("private", "busy", when: new() { InstanceTypes = ["invite"] }) };
        var here = Instance("invite");

        var contextFirst = Evaluate(Settings(time, context), here);
        await Assert.That(contextFirst.Status!.RuleId).IsEqualTo("private");
        await Assert.That(contextFirst.Rules.Select(r => r.List)).IsEquivalentTo(new[] { "context", "time" });

        var timeFirst = Evaluate(Settings(time, context, order: StatusRuleOrder.TimeFirst), here);
        await Assert.That(timeFirst.Status!.RuleId).IsEqualTo("evenings");

        // Outside the context the time rule has the field either way.
        await Assert.That(Evaluate(Settings(time, context), Instance("public")).Status!.RuleId).IsEqualTo("evenings");
    }

    [Test]
    public async Task A_time_window_holds_from_its_start_up_to_its_end()
    {
        var window = Window("09:00", "17:00");
        await Assert.That(Matches(window, at: Utc(2026, 10, 14, 8, 59))).IsFalse();
        await Assert.That(Matches(window, at: Utc(2026, 10, 14, 9, 0))).IsTrue();
        await Assert.That(Matches(window, at: Utc(2026, 10, 14, 16, 59))).IsTrue();
        await Assert.That(Matches(window, at: Utc(2026, 10, 14, 17, 0))).IsFalse();
        // The same start and end is the whole day.
        await Assert.That(Matches(Window("09:00", "09:00"), at: Utc(2026, 10, 14, 3, 0))).IsTrue();
    }

    [Test]
    public async Task A_window_that_crosses_midnight_holds_on_both_sides_of_it()
    {
        var night = Window("22:00", "06:00");
        await Assert.That(Matches(night, at: Utc(2026, 10, 14, 21, 59))).IsFalse();
        await Assert.That(Matches(night, at: Utc(2026, 10, 14, 22, 0))).IsTrue();
        await Assert.That(Matches(night, at: Utc(2026, 10, 15, 0, 0))).IsTrue();
        await Assert.That(Matches(night, at: Utc(2026, 10, 15, 5, 59))).IsTrue();
        await Assert.That(Matches(night, at: Utc(2026, 10, 15, 6, 0))).IsFalse();
    }

    [Test]
    public async Task Weekdays_are_those_of_the_day_the_window_started_on()
    {
        // 14 October 2026 is a Wednesday (3).
        await Assert.That(Matches(Window("09:00", "17:00", 3), at: Utc(2026, 10, 14, 12))).IsTrue();
        await Assert.That(Matches(Window("09:00", "17:00", 4), at: Utc(2026, 10, 14, 12))).IsFalse();
        await Assert.That(Matches(new() { Weekdays = [3] }, at: Utc(2026, 10, 14, 23, 59))).IsTrue();
        await Assert.That(Matches(new() { Weekdays = [3] }, at: Utc(2026, 10, 15, 0, 0))).IsFalse();

        // Friday night runs into Saturday morning, and Saturday night is not Friday's.
        var fridayNight = Window("22:00", "02:00", 5);
        await Assert.That(Matches(fridayNight, at: Utc(2026, 10, 16, 23))).IsTrue();
        await Assert.That(Matches(fridayNight, at: Utc(2026, 10, 17, 1))).IsTrue();
        await Assert.That(Matches(fridayNight, at: Utc(2026, 10, 17, 23))).IsFalse();
        await Assert.That(Matches(fridayNight, at: Utc(2026, 10, 16, 1))).IsFalse();

        var failed = Evaluate(Settings(time: [Rule("r", when: Window("09:00", "17:00", 4))]), at: Utc(2026, 10, 14, 12)).Rules[0].Failed;
        await Assert.That(failed).IsEquivalentTo(new[] { "weekdays" });
    }

    [Test]
    public async Task The_window_is_read_in_the_accounts_zone()
    {
        var evening = Window("18:00", "23:00");
        // 17:30 UTC is 19:30 in Oslo in summer and 02:30 the next day in Tokyo.
        var at = Utc(2026, 7, 1, 17, 30);
        await Assert.That(Matches(evening, at: at)).IsFalse();
        await Assert.That(Matches(evening, at: at, zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(evening, at: at, zone: "Asia/Tokyo")).IsFalse();

        var result = Evaluate(Settings(zone: "Asia/Tokyo"), at: at);
        await Assert.That(result.LocalTime).IsEqualTo("2026-07-02T02:30");
        await Assert.That(result.Weekday).IsEqualTo(4);
        await Assert.That(result.TimeZone).IsEqualTo("Asia/Tokyo");
        // A zone nobody knows is read as UTC rather than failing the evaluation.
        await Assert.That(Evaluate(Settings(zone: "Mars/Olympus"), at: at).TimeZone).IsEqualTo("UTC");
    }

    [Test]
    public async Task On_the_day_the_clocks_go_forward_the_window_keeps_its_wall_clock_hours()
    {
        // Europe/Oslo, 29 March 2026: 02:00 becomes 03:00, so UTC+1 before 01:00 UTC and UTC+2 after.
        var morning = Window("08:00", "09:00");
        await Assert.That(Matches(morning, at: Utc(2026, 3, 28, 7, 30), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(morning, at: Utc(2026, 3, 29, 6, 30), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(morning, at: Utc(2026, 3, 29, 7, 30), zone: "Europe/Oslo")).IsFalse();

        // A window inside the hour that does not exist never starts: 01:59 is followed by 03:00.
        var skipped = Window("02:15", "02:45");
        await Assert.That(Matches(skipped, at: Utc(2026, 3, 29, 0, 59), zone: "Europe/Oslo")).IsFalse();
        await Assert.That(Matches(skipped, at: Utc(2026, 3, 29, 1, 0), zone: "Europe/Oslo")).IsFalse();
        // One that spans it holds until its end on the new clock.
        var spanning = Window("01:30", "03:30");
        await Assert.That(Matches(spanning, at: Utc(2026, 3, 29, 0, 45), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(spanning, at: Utc(2026, 3, 29, 1, 15), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(spanning, at: Utc(2026, 3, 29, 1, 30), zone: "Europe/Oslo")).IsFalse();
    }

    [Test]
    public async Task On_the_day_the_clocks_go_back_the_repeated_hour_is_inside_the_window_both_times()
    {
        // Europe/Oslo, 25 October 2026: 03:00 becomes 02:00, so 02:30 comes at 00:30 UTC and again at 01:30 UTC.
        var window = Window("02:00", "03:00");
        await Assert.That(Matches(window, at: Utc(2026, 10, 24, 23, 59), zone: "Europe/Oslo")).IsFalse();
        await Assert.That(Matches(window, at: Utc(2026, 10, 25, 0, 30), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(window, at: Utc(2026, 10, 25, 1, 30), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(window, at: Utc(2026, 10, 25, 2, 0), zone: "Europe/Oslo")).IsFalse();

        // A night across the change is an hour longer, and still ends at 06:00 on the wall.
        var night = Window("22:00", "06:00");
        await Assert.That(Matches(night, at: Utc(2026, 10, 25, 4, 59), zone: "Europe/Oslo")).IsTrue();
        await Assert.That(Matches(night, at: Utc(2026, 10, 25, 5, 0), zone: "Europe/Oslo")).IsFalse();
    }

    [Test]
    public async Task Game_running_and_in_an_instance_are_asked_either_way()
    {
        await Assert.That(Matches(new() { GameRunning = true }, Nowhere)).IsFalse();
        await Assert.That(Matches(new() { GameRunning = false }, Nowhere)).IsTrue();
        await Assert.That(Matches(new() { GameRunning = true }, Instance())).IsTrue();
        await Assert.That(Matches(new() { InInstance = true }, Nowhere)).IsFalse();
        await Assert.That(Matches(new() { InInstance = false }, Nowhere)).IsTrue();
        await Assert.That(Matches(new() { InInstance = true }, Instance())).IsTrue();
        await Assert.That(Matches(new() { InInstance = false }, Instance())).IsFalse();
    }

    [Test]
    public async Task The_instance_type_and_the_instances_group_must_be_among_those_picked()
    {
        foreach (var type in StatusAutomationStore.InstanceTypes)
        {
            await Assert.That(Matches(new() { InstanceTypes = [type] }, Instance(type))).IsTrue();
            await Assert.That(Matches(new() { InstanceTypes = [type] }, Instance(type == "public" ? "invite" : "public"))).IsFalse();
        }
        await Assert.That(Matches(new() { InstanceTypes = ["friends", "friends+"] }, Instance("friends+"))).IsTrue();
        await Assert.That(Matches(new() { InstanceTypes = ["public"] }, Nowhere)).IsFalse();

        await Assert.That(Matches(new() { GroupIds = ["grp_a", "grp_b"] }, Instance("groupOnly", group: "grp_b"))).IsTrue();
        await Assert.That(Matches(new() { GroupIds = ["grp_a"] }, Instance("groupOnly", group: "grp_b"))).IsFalse();
        await Assert.That(Matches(new() { GroupIds = ["grp_a"] }, Instance("public"))).IsFalse();
    }

    [Test]
    public async Task Player_and_friend_counts_hold_within_their_bounds_and_only_in_an_instance()
    {
        await Assert.That(Matches(new() { MinPlayers = 3 }, Instance(players: 2))).IsFalse();
        await Assert.That(Matches(new() { MinPlayers = 3 }, Instance(players: 3))).IsTrue();
        await Assert.That(Matches(new() { MaxPlayers = 1 }, Instance(players: 1))).IsTrue();
        await Assert.That(Matches(new() { MaxPlayers = 1 }, Instance(players: 2))).IsFalse();
        await Assert.That(Matches(new() { MinFriends = 1 }, Instance(players: 5, friends: 0))).IsFalse();
        await Assert.That(Matches(new() { MinFriends = 1 }, Instance(players: 5, friends: 1))).IsTrue();
        await Assert.That(Matches(new() { MaxFriends = 0 }, Instance(players: 5, friends: 0))).IsTrue();
        await Assert.That(Matches(new() { MaxFriends = 0 }, Instance(players: 5, friends: 2))).IsFalse();
        await Assert.That(Matches(new() { MinPlayers = 2, MaxPlayers = 4, MinFriends = 1 }, Instance(players: 3, friends: 1))).IsTrue();
        // "At most" is about an instance too: being in none is not being alone in one.
        await Assert.That(Matches(new() { MaxPlayers = 1 }, Nowhere)).IsFalse();
        await Assert.That(Matches(new() { MaxFriends = 0 }, Nowhere)).IsFalse();
    }

    [Test]
    public async Task A_picked_friend_a_favorite_friend_group_and_a_favorite_world_group_hold_when_any_of_them_is_there()
    {
        await Assert.That(Matches(new() { FriendIds = ["usr_a", "usr_b"] }, Instance(present: ["usr_me", "usr_b"]))).IsTrue();
        await Assert.That(Matches(new() { FriendIds = ["usr_a"] }, Instance(present: ["usr_me", "usr_b"]))).IsFalse();
        await Assert.That(Matches(new() { FriendIds = ["usr_a"] }, Nowhere)).IsFalse();

        await Assert.That(Matches(new() { FriendGroups = ["friend:group_0", "local:Close"] }, Instance(friendGroups: ["local:Close"]))).IsTrue();
        await Assert.That(Matches(new() { FriendGroups = ["friend:group_0"] }, Instance(friendGroups: ["friend:group_1"]))).IsFalse();

        await Assert.That(Matches(new() { WorldGroups = ["world:worlds1"] }, Instance(worldGroups: ["world:worlds1", "local:Chill"]))).IsTrue();
        await Assert.That(Matches(new() { WorldGroups = ["world:worlds2"] }, Instance(worldGroups: ["world:worlds1"]))).IsFalse();
    }

    [Test]
    public async Task Every_condition_given_must_hold_and_the_ones_that_do_not_are_named()
    {
        var when = new StatusRuleConditions { InstanceTypes = ["invite"], MinFriends = 2, GameRunning = true, TimeStart = "10:00", TimeEnd = "11:00" };
        var trace = Evaluate(Settings(context: [Rule("r", when: when)]), Instance("invite", players: 3, friends: 1)).Rules[0];
        await Assert.That(trace.Outcome).IsEqualTo(StatusRuleOutcome.Failed);
        await Assert.That(trace.Failed).IsEquivalentTo(new[] { "time", "minFriends" });

        await Assert.That(Matches(when, Instance("invite", players: 3, friends: 2), Utc(2026, 10, 14, 10, 30))).IsTrue();
    }

    // ---- what to write and what to remember ----

    private static readonly StatusAutomationState Fresh = new();

    [Test]
    public async Task The_first_claim_remembers_what_was_there_and_writes_only_what_differs()
    {
        var plan = StatusPlanner.Plan(Fresh, "busy", null, "active", "hello");
        await Assert.That(plan.WriteStatus).IsEqualTo("busy");
        await Assert.That(plan.WriteDescription).IsNull();
        await Assert.That(plan.State.Status!.Baseline).IsEqualTo("active");
        await Assert.That(plan.State.Description).IsNull();

        // Already what the rule asks for: held, with nothing to send.
        var same = StatusPlanner.Plan(Fresh, "busy", "hello", "busy", "hello");
        await Assert.That(same.Writes).IsFalse();
        await Assert.That(same.State.Status!.Baseline).IsEqualTo("busy");
    }

    [Test]
    public async Task A_rule_that_keeps_matching_plans_no_second_write()
    {
        var first = StatusPlanner.Plan(Fresh, "busy", "do not disturb", "active", "");
        var again = StatusPlanner.Plan(first.State, "busy", "do not disturb", "busy", "do not disturb");
        await Assert.That(again.Writes).IsFalse();
        await Assert.That(again.State).IsEqualTo(first.State);

        // VRChat changed the text it was sent: that is what is seen from then on, and it is not sent again.
        var seen = first.State with { Description = first.State.Description! with { Seen = "do not" } };
        await Assert.That(StatusPlanner.Plan(seen, "busy", "do not disturb", "busy", "do not").Writes).IsFalse();
    }

    [Test]
    public async Task Another_rule_taking_over_keeps_the_first_baseline()
    {
        var first = StatusPlanner.Plan(Fresh, "busy", null, "active", "");
        var second = StatusPlanner.Plan(first.State, "ask me", null, "busy", "");
        await Assert.That(second.WriteStatus).IsEqualTo("ask me");
        await Assert.That(second.State.Status!.Baseline).IsEqualTo("active");
    }

    [Test]
    public async Task When_nothing_claims_a_field_any_more_its_baseline_goes_back()
    {
        var held = StatusPlanner.Plan(Fresh, "busy", "away", "active", "hello").State;
        var restore = StatusPlanner.Plan(held, null, null, "busy", "away");
        await Assert.That(restore.WriteStatus).IsEqualTo("active");
        await Assert.That(restore.WriteDescription).IsEqualTo("hello");
        await Assert.That(restore.State.Status).IsNull();
        await Assert.That(restore.State.Description).IsNull();

        // Only the description's claim ends: the status stays held.
        var partly = StatusPlanner.Plan(held, "busy", null, "busy", "away");
        await Assert.That(partly.WriteStatus).IsNull();
        await Assert.That(partly.WriteDescription).IsEqualTo("hello");
        await Assert.That(partly.State.Status).IsNotNull();
    }

    [Test]
    public async Task A_change_by_hand_is_the_new_baseline_and_is_not_fought()
    {
        var held = StatusPlanner.Plan(Fresh, "busy", null, "active", "").State;

        // The user picked join me while the rule still asks for busy.
        var yielded = StatusPlanner.Plan(held, "busy", null, "join me", "");
        await Assert.That(yielded.Writes).IsFalse();
        await Assert.That(yielded.State.Status).IsNull();
        await Assert.That(yielded.State.Yielded).IsNotNull();

        // The same outcome again writes nothing, however often it is asked.
        await Assert.That(StatusPlanner.Plan(yielded.State, "busy", null, "join me", "").Writes).IsFalse();

        // The rule ends: nothing to put back, the user's choice stays, and the override is forgotten.
        var ended = StatusPlanner.Plan(yielded.State, null, null, "join me", "");
        await Assert.That(ended.Writes).IsFalse();
        await Assert.That(ended.State.Yielded).IsNull();

        // The next time a rule matches it applies again, over the user's choice as the baseline.
        var next = StatusPlanner.Plan(ended.State, "busy", null, "join me", "");
        await Assert.That(next.WriteStatus).IsEqualTo("busy");
        await Assert.That(next.State.Status!.Baseline).IsEqualTo("join me");

        // A different outcome while overridden applies at once.
        var other = StatusPlanner.Plan(yielded.State, "ask me", null, "join me", "");
        await Assert.That(other.WriteStatus).IsEqualTo("ask me");
        await Assert.That(other.State.Status!.Baseline).IsEqualTo("join me");
    }

    [Test]
    public async Task A_change_by_hand_with_no_rule_claiming_leaves_nothing_held()
    {
        var held = StatusPlanner.Plan(Fresh, "busy", null, "active", "").State;
        var plan = StatusPlanner.Plan(held, null, null, "ask me", "");
        await Assert.That(plan.Writes).IsFalse();
        await Assert.That(plan.State.Status).IsNull();
        await Assert.That(plan.State.Yielded).IsNull();
    }

    // ---- what may be saved ----

    private static string? Refused(StatusAutomationSettings settings) => StatusAutomationStore.Validate(StatusAutomationStore.Normalize(settings))?.Detail;

    [Test]
    public async Task Rules_the_server_accepts_are_saved_and_the_others_say_why()
    {
        await Assert.That(Refused(Settings(
            time: [Rule("t", when: Window("22:00", "06:00", 5, 6))],
            context: [Rule("c", status: null, description: "", when: new() { InstanceTypes = ["invite+"], FriendGroups = ["friend:group_0", "local:Close"], WorldGroups = ["world:worlds1"], GroupIds = ["grp_a"], MinPlayers = 1, MaxPlayers = 4 })],
            zone: "Europe/Oslo"))).IsNull();

        await Assert.That(Refused(Settings(zone: "Mars/Olympus"))).Contains("time zone");
        await Assert.That(Refused(Settings(order: "sideways"))).Contains("order");
        await Assert.That(Refused(Settings(context: [Rule("a"), Rule("a")]))).Contains("share the id");
        await Assert.That(Refused(Settings(context: [Rule("")]))).Contains("id");
        await Assert.That(Refused(Settings(context: [Rule("a", status: null)]))).Contains("sets nothing");
        await Assert.That(Refused(Settings(context: [Rule("a", status: "offline")]))).Contains("not a status");
        await Assert.That(Refused(Settings(context: [Rule("a", description: new string('x', 33))]))).Contains("32");
        await Assert.That(Refused(Settings(context: [Rule("a", description: new string('x', 32))]))).IsNull();
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { TimeStart = "22:00" })]))).Contains("both");
        await Assert.That(Refused(Settings(context: [Rule("a", when: Window("25:00", "06:00"))]))).Contains("HH:mm");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { Weekdays = [7] })]))).Contains("weekdays");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { InstanceTypes = ["secret"] })]))).Contains("instance type");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { MinPlayers = 5, MaxPlayers = 2 })]))).Contains("players");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { MinFriends = -1 })]))).Contains("count");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { FriendGroups = ["group_0"] })]))).Contains("friend group");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { WorldGroups = ["friend:group_0"] })]))).Contains("world group");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { GroupIds = ["usr_x"] })]))).Contains("group id");
        await Assert.That(Refused(Settings(context: [Rule("a", when: new() { FriendIds = [.. Enumerable.Range(0, 51).Select(i => $"usr_{i}")] })]))).Contains("at most");
        await Assert.That(Refused(Settings(context: [.. Enumerable.Range(0, 33).Select(i => Rule($"r{i}"))]))).Contains("at most 32");

        // A time rule asks about the time and nothing else.
        await Assert.That(Refused(Settings(time: [Rule("t")]))).Contains("time window or weekdays");
        await Assert.That(Refused(Settings(time: [Rule("t", when: new() { TimeStart = "08:00", TimeEnd = "09:00", InInstance = true })]))).Contains("context rule");
    }

    [Test]
    public async Task What_json_leaves_null_is_read_as_empty()
    {
        var body = new StatusAutomationSettings
        {
            TimeZone = null!, Order = null!, TimeRules = null!,
            ContextRules = [new StatusRule { Id = "a", Name = null!, Status = "busy", Conditions = new StatusRuleConditions { Weekdays = null!, FriendIds = null!, TimeStart = "", TimeEnd = "" } }, new StatusRule { Id = "b", Status = "busy", Conditions = null! }],
        };
        var settings = StatusAutomationStore.Normalize(body);
        await Assert.That(StatusAutomationStore.Validate(settings)).IsNull();
        await Assert.That(settings.Order).IsEqualTo(StatusRuleOrder.ContextFirst);
        await Assert.That(settings.ContextRules[0].Conditions.TimeStart).IsNull();
        await Assert.That(StatusRuleEvaluator.Evaluate(settings, Nowhere, Now).Status!.RuleId).IsEqualTo("a");
    }
}
